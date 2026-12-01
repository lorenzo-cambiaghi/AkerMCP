// akermcp_plug.hpp: the AkerMCP plug for C++ engines. One header, C++17, no dependencies beyond the OS sockets.
//
// An engine implements akermcp::Engine (its scene, and what else it has: capture, play, input, a scripting language),
// creates an akermcp::Plug with the address `aker-mcp remote` printed, and calls plug.update() once a frame on its main
// thread. The AI then drives it with AkerMCP's tools as it drives Unity, Godot or Stride. Protocol: docs/remote.md.
//
// Development only: whoever holds the bridge's token can do whatever this engine's Engine implementation allows.
//
// Copyright Lorenzo Cambiaghi. Licensed under the Apache License, Version 2.0.
#pragma once

#include <algorithm>
#include <array>
#include <atomic>
#include <cctype>
#include <clocale>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <locale>
#include <deque>
#include <mutex>
#include <optional>
#include <random>
#include <sstream>
#include <stdexcept>
#include <string>
#include <thread>
#include <type_traits>
#include <utility>
#include <vector>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#ifdef _MSC_VER
#pragma comment(lib, "ws2_32.lib")
#endif
#else
#include <arpa/inet.h>
#include <cerrno>
#include <fcntl.h>
#include <netdb.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <sys/socket.h>
#include <unistd.h>
#endif

namespace akermcp {

/// What a request fails with: its message is what the AI reads, so say what went wrong in words.
struct Error : std::runtime_error {
    explicit Error(const std::string& message) : std::runtime_error(message) {}
};

/**
 * Engine::get or Engine::set does not know this property name. Only this lets the plug try the property it is part of
 * ("position" for "position.y"); any other Error is the engine's answer and reaches the AI as it is. An engine that
 * refused a value with a plain Error used to be gone round: the plug wrote the whole "position" instead.
 */
struct UnknownProperty : Error {
    explicit UnknownProperty(const std::string& message) : Error(message) {}
};

// =====================================================================================================================
// Json: the values that cross the wire.
// =====================================================================================================================

class Json {
public:
    enum class Type { Null, Bool, Number, String, Array, Object };
    using Array = std::vector<Json>;
    using Object = std::vector<std::pair<std::string, Json>>; // in insertion order

    Json() = default;
    Json(std::nullptr_t) {}
    Json(bool b) : type_(Type::Bool), bool_(b) {}
    template <class T, std::enable_if_t<std::is_arithmetic_v<T> && !std::is_same_v<T, bool>, int> = 0>
    Json(T n) : type_(Type::Number), number_(static_cast<double>(n)) {}
    Json(const char* s) : type_(Type::String), string_(s ? s : "") {}
    Json(std::string s) : type_(Type::String), string_(std::move(s)) {}
    Json(Array a) : type_(Type::Array), array_(std::move(a)) {}
    Json(Object o) : type_(Type::Object), object_(std::move(o)) {}

    static Json array() { return Json(Array{}); }
    static Json object() { return Json(Object{}); }

    Type type() const { return type_; }
    bool isNull() const { return type_ == Type::Null; }
    bool isBool() const { return type_ == Type::Bool; }
    bool isNumber() const { return type_ == Type::Number; }
    bool isString() const { return type_ == Type::String; }
    bool isArray() const { return type_ == Type::Array; }
    bool isObject() const { return type_ == Type::Object; }

    bool asBool() const { expect(Type::Bool, "true or false"); return bool_; }
    double asNumber() const { expect(Type::Number, "a number"); return number_; }
    const std::string& asString() const { expect(Type::String, "a string"); return string_; }
    const Array& asArray() const { expect(Type::Array, "an array"); return array_; }
    const Object& asObject() const { expect(Type::Object, "an object"); return object_; }
    Array& asArray() { expect(Type::Array, "an array"); return array_; }
    Object& asObject() { expect(Type::Object, "an object"); return object_; }

    /// A member, or null when there is none (or this is not an object).
    const Json& operator[](const std::string& key) const {
        if (type_ == Type::Object)
            for (auto& kv : object_) if (kv.first == key) return kv.second;
        return nullJson();
    }
    /// A member to write, added when missing; a null becomes an object.
    Json& operator[](const std::string& key) {
        if (type_ == Type::Null) type_ = Type::Object;
        expect(Type::Object, "an object");
        for (auto& kv : object_) if (kv.first == key) return kv.second;
        object_.emplace_back(key, Json());
        return object_.back().second;
    }
    const Json& operator[](size_t i) const {
        return type_ == Type::Array && i < array_.size() ? array_[i] : nullJson();
    }
    bool has(const std::string& key) const {
        if (type_ != Type::Object) return false;
        for (auto& kv : object_) if (kv.first == key) return true;
        return false;
    }
    size_t size() const { return type_ == Type::Array ? array_.size() : type_ == Type::Object ? object_.size() : 0; }
    void push(Json v) {
        if (type_ == Type::Null) type_ = Type::Array;
        expect(Type::Array, "an array");
        array_.push_back(std::move(v));
    }

    /// The string this value is, or its JSON text.
    std::string text() const { return type_ == Type::String ? string_ : dump(); }

    std::string dump() const {
        std::string out;
        write(out);
        return out;
    }

    static Json parse(const std::string& text) {
        size_t i = 0;
        Json v = parseValue(text, i, 0);
        skipSpace(text, i);
        if (i != text.size()) throw Error("JSON: unexpected text after the value");
        return v;
    }

    friend bool operator==(const Json& a, const Json& b) { return a.dump() == b.dump(); }
    friend bool operator!=(const Json& a, const Json& b) { return !(a == b); }

private:
    Type type_ = Type::Null;
    bool bool_ = false;
    double number_ = 0;
    std::string string_;
    Array array_;
    Object object_;

    static const Json& nullJson() {
        static const Json n;
        return n;
    }

    void expect(Type t, const char* what) const {
        if (type_ != t) throw Error(std::string("expected ") + what + ", got " + dump());
    }

    static void writeString(std::string& out, const std::string& s) {
        out += '"';
        for (unsigned char c : s) {
            switch (c) {
                case '"': out += "\\\""; break;
                case '\\': out += "\\\\"; break;
                case '\n': out += "\\n"; break;
                case '\r': out += "\\r"; break;
                case '\t': out += "\\t"; break;
                case '\b': out += "\\b"; break;
                case '\f': out += "\\f"; break;
                default:
                    if (c < 0x20) {
                        char buf[8];
                        std::snprintf(buf, sizeof buf, "\\u%04x", c);
                        out += buf;
                    } else {
                        out += static_cast<char>(c);
                    }
            }
        }
        out += '"';
    }

    void write(std::string& out) const {
        switch (type_) {
            case Type::Null: out += "null"; break;
            case Type::Bool: out += bool_ ? "true" : "false"; break;
            case Type::Number: out += formatNumber(number_); break;
            case Type::String: writeString(out, string_); break;
            case Type::Array:
                out += '[';
                for (size_t i = 0; i < array_.size(); i++) {
                    if (i) out += ',';
                    array_[i].write(out);
                }
                out += ']';
                break;
            case Type::Object:
                out += '{';
                for (size_t i = 0; i < object_.size(); i++) {
                    if (i) out += ',';
                    writeString(out, object_[i].first);
                    out += ':';
                    object_[i].second.write(out);
                }
                out += '}';
                break;
        }
    }

    // Numbers in the "C" locale whatever the process's: an engine that called setlocale(LC_ALL, "") on an Italian
    // system wrote 1.5 as "1,5", which is not JSON, and could not read "2.5" (every request with a fraction was dropped).
    static bool readNumber(const std::string& text, double& value) {
        std::istringstream in(text);
        in.imbue(std::locale::classic());
        in >> value;
        if (!in.fail() && in.peek() == std::char_traits<char>::eof()) return true;
        // Out of the double's range ("1e-400"): the stream gives up where strtod gives the nearest value, 0 for an
        // underflow. strtod reads the C locale's decimal point, so that is the one it is handed.
        std::string local = text;
        const char* point = std::localeconv()->decimal_point;
        size_t dot = local.find('.');
        if (dot != std::string::npos && point && *point && *point != '.') local.replace(dot, 1, point);
        char* end = nullptr;
        double v = std::strtod(local.c_str(), &end);
        if (!end || *end != '\0' || !std::isfinite(v)) return false; // an overflow has no JSON to come back as
        value = v;
        return true;
    }

    /// The shortest text that reads back as the same double: 0.1 is "0.1", not "0.10000000000000001".
    static std::string formatNumber(double v) {
        if (!std::isfinite(v)) return "null";
        if (v == 0) return "0";
        if (v == std::floor(v) && std::fabs(v) < 1e15) return std::to_string(static_cast<long long>(v));
        std::string text;
        for (int precision : {15, 16, 17}) {
            std::ostringstream out;
            out.imbue(std::locale::classic());
            out.precision(precision);
            out << v;
            text = out.str();
            double back = 0;
            if (readNumber(text, back) && back == v) break;
        }
        return text;
    }

    static void skipSpace(const std::string& t, size_t& i) {
        while (i < t.size() && (t[i] == ' ' || t[i] == '\n' || t[i] == '\r' || t[i] == '\t')) i++;
    }

    static void appendUtf8(std::string& out, uint32_t cp) {
        if (cp < 0x80) out += static_cast<char>(cp);
        else if (cp < 0x800) { out += static_cast<char>(0xC0 | (cp >> 6)); out += static_cast<char>(0x80 | (cp & 0x3F)); }
        else if (cp < 0x10000) {
            out += static_cast<char>(0xE0 | (cp >> 12));
            out += static_cast<char>(0x80 | ((cp >> 6) & 0x3F));
            out += static_cast<char>(0x80 | (cp & 0x3F));
        } else {
            out += static_cast<char>(0xF0 | (cp >> 18));
            out += static_cast<char>(0x80 | ((cp >> 12) & 0x3F));
            out += static_cast<char>(0x80 | ((cp >> 6) & 0x3F));
            out += static_cast<char>(0x80 | (cp & 0x3F));
        }
    }

    static uint32_t hex4(const std::string& t, size_t& i) {
        if (i + 4 > t.size()) throw Error("JSON: a \\u escape needs four hex digits");
        uint32_t v = 0;
        for (int k = 0; k < 4; k++) {
            char c = t[i++];
            v <<= 4;
            if (c >= '0' && c <= '9') v |= c - '0';
            else if (c >= 'a' && c <= 'f') v |= c - 'a' + 10;
            else if (c >= 'A' && c <= 'F') v |= c - 'A' + 10;
            else throw Error("JSON: a \\u escape needs four hex digits");
        }
        return v;
    }

    static std::string parseString(const std::string& t, size_t& i) {
        if (t[i] != '"') throw Error("JSON: expected a string");
        i++;
        std::string out;
        while (true) {
            if (i >= t.size()) throw Error("JSON: unterminated string");
            char c = t[i++];
            if (c == '"') break;
            if (static_cast<unsigned char>(c) < 0x20) throw Error("JSON: a control character inside a string must be escaped");
            if (c != '\\') { out += c; continue; }
            if (i >= t.size()) throw Error("JSON: unterminated escape");
            char e = t[i++];
            switch (e) {
                case '"': out += '"'; break;
                case '\\': out += '\\'; break;
                case '/': out += '/'; break;
                case 'b': out += '\b'; break;
                case 'f': out += '\f'; break;
                case 'n': out += '\n'; break;
                case 'r': out += '\r'; break;
                case 't': out += '\t'; break;
                case 'u': {
                    uint32_t cp = hex4(t, i);
                    if (cp >= 0xD800 && cp <= 0xDBFF && i + 6 <= t.size() && t[i] == '\\' && t[i + 1] == 'u') {
                        size_t j = i + 2;
                        uint32_t low = hex4(t, j);
                        if (low >= 0xDC00 && low <= 0xDFFF) {
                            cp = 0x10000 + ((cp - 0xD800) << 10) + (low - 0xDC00);
                            i = j;
                        }
                    }
                    if (cp >= 0xD800 && cp <= 0xDFFF) cp = 0xFFFD; // half a pair is no character: UTF-8 has none for it
                    appendUtf8(out, cp);
                    break;
                }
                default: throw Error("JSON: unknown escape");
            }
        }
        return out;
    }

    static Json parseValue(const std::string& t, size_t& i, int depth) {
        if (depth > 256) throw Error("JSON: nested too deep");
        skipSpace(t, i);
        if (i >= t.size()) throw Error("JSON: unexpected end");
        char c = t[i];
        if (c == '{') {
            i++;
            Json o = Json::object();
            skipSpace(t, i);
            if (i < t.size() && t[i] == '}') { i++; return o; }
            while (true) {
                skipSpace(t, i);
                if (i >= t.size()) throw Error("JSON: unterminated object");
                std::string key = parseString(t, i);
                skipSpace(t, i);
                if (i >= t.size() || t[i] != ':') throw Error("JSON: expected ':'");
                i++;
                o.object_.emplace_back(std::move(key), parseValue(t, i, depth + 1));
                skipSpace(t, i);
                if (i < t.size() && t[i] == ',') { i++; continue; }
                if (i < t.size() && t[i] == '}') { i++; return o; }
                throw Error("JSON: expected ',' or '}'");
            }
        }
        if (c == '[') {
            i++;
            Json a = Json::array();
            skipSpace(t, i);
            if (i < t.size() && t[i] == ']') { i++; return a; }
            while (true) {
                a.array_.push_back(parseValue(t, i, depth + 1));
                skipSpace(t, i);
                if (i < t.size() && t[i] == ',') { i++; continue; }
                if (i < t.size() && t[i] == ']') { i++; return a; }
                throw Error("JSON: expected ',' or ']'");
            }
        }
        if (c == '"') return Json(parseString(t, i));
        if (t.compare(i, 4, "true") == 0) { i += 4; return Json(true); }
        if (t.compare(i, 5, "false") == 0) { i += 5; return Json(false); }
        if (t.compare(i, 4, "null") == 0) { i += 4; return Json(); }
        // JSON's grammar, exactly: -?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?
        size_t start = i;
        auto digits = [&] { size_t from = i; while (i < t.size() && std::isdigit(static_cast<unsigned char>(t[i]))) i++; return i > from; };
        if (i < t.size() && t[i] == '-') i++;
        if (i < t.size() && t[i] == '0') i++;
        else if (!(i < t.size() && t[i] >= '1' && t[i] <= '9' && digits())) throw Error(start == i ? "JSON: unexpected character" : "JSON: malformed number");
        if (i < t.size() && t[i] == '.') { i++; if (!digits()) throw Error("JSON: malformed number"); }
        if (i < t.size() && (t[i] == 'e' || t[i] == 'E')) {
            i++;
            if (i < t.size() && (t[i] == '+' || t[i] == '-')) i++;
            if (!digits()) throw Error("JSON: malformed number");
        }
        double v = 0;
        if (!readNumber(t.substr(start, i - start), v)) throw Error("JSON: malformed number");
        return Json(v);
    }
};

// =====================================================================================================================
// What an engine says about itself.
// =====================================================================================================================

/// A node: its path (the engine's own, absolute, slash-separated: "/Player/Gun"), its name and its type.
struct NodeInfo {
    std::string path, name, type;
};

struct PropertyInfo {
    std::string name;     // the dot path set_property takes: "position", "material.color"
    std::string type;     // "number", "boolean", "string", "Vector2", "Color", ...
    Json value;
    bool canWrite = true;
};

struct MethodInfo {
    std::string name;
    std::string returnType = "any";
    std::vector<std::pair<std::string, std::string>> parameters; // name, type
};

struct Query {
    std::string type, name, tag; // name may hold '*'
    int max = 100;
    bool includeInactive = false;
};

/// RGBA, 8 bits a channel, rows from the top.
struct Image {
    int width = 0, height = 0;
    std::vector<uint8_t> rgba;
};

struct PlayState {
    bool isPlaying = false, isPaused = false;
    double time = 0, fps = 0;
    long long frameCount = 0;
};

/// One send_input event. key is canonical: "Space", "Enter", "Escape", "Up", "W", "5", "F1".
struct InputEvent {
    std::string type = "key"; // key, mouse_button, mouse_move, action
    std::string key, button, action;
    bool pressed = true;
    double x = 0, y = 0, holdMs = 0;
};

/// The value of one probe, or why it failed.
struct ProbeValue {
    Json value;
    std::string error; // empty when it worked
};

/**
 * The engine, as the plug sees it. Every method is called on the engine's main thread, from Plug::update(). Throw
 * akermcp::Error with a sentence when something cannot be done: the AI reads it.
 *
 * The scene methods are the core. The rest is optional: say yes in has*() and override the methods that go with it.
 */
class Engine {
public:
    virtual ~Engine() = default;

    // ---- the scene ----------------------------------------------------------------------------------------------
    virtual std::vector<NodeInfo> roots() = 0;
    virtual std::optional<NodeInfo> node(const std::string& path) = 0;
    virtual std::vector<NodeInfo> children(const std::string& path) = 0;
    /// What inspect shows, and the names set_property takes.
    virtual std::vector<PropertyInfo> properties(const std::string& path) = 0;
    /// A property's value. "position.y" may be asked for: throw UnknownProperty for a name the engine does not know, and
    /// the plug reads "position" and goes into it itself.
    virtual Json get(const std::string& path, const std::string& property) = 0;
    /// Writes a property. For a name it does not know, throw UnknownProperty: "position.y" then becomes a read-modify-
    /// write of "position". A value it refuses is a plain Error, which the AI reads as it is.
    virtual void set(const std::string& path, const std::string& property, const Json& value) = 0;

    virtual std::vector<MethodInfo> methods(const std::string& /*path*/) { return {}; }
    virtual Json call(const std::string& path, const std::string& method, const Json& /*args*/) {
        throw Error(path + " has no method '" + method + "'");
    }
    virtual NodeInfo create(const std::string& type, const std::string& /*name*/, const std::string& /*parent*/) {
        throw Error("this engine cannot create a '" + type + "' through AkerMCP");
    }
    virtual bool remove(const std::string& path, bool /*recursive*/) {
        throw Error("this engine cannot delete " + path + " through AkerMCP");
    }
    /// The default walks the whole tree from roots() and matches name and type.
    virtual std::vector<NodeInfo> query(const Query& q);

    // ---- probes and code ------------------------------------------------------------------------------------------
    /// The language execute and the probes take, if the engine runs one ("lua", "python"). Empty: no execute, and a
    /// probe is a scene path and a property path, "/Player:position.y", read with get().
    virtual std::string language() { return ""; }
    /// Runs code in language(); returns its value. Only called when language() is not empty.
    virtual Json execute(const std::string& /*code*/, std::string& /*output*/) { throw Error("this engine runs no code"); }
    /// Evaluates expressions in language(), all in the same frame. Only called when language() is not empty.
    virtual std::vector<ProbeValue> evaluate(const std::vector<std::string>& expressions) {
        return std::vector<ProbeValue>(expressions.size(), ProbeValue{Json(), "this engine evaluates no expressions"});
    }

    // ---- optional capabilities --------------------------------------------------------------------------------------
    virtual bool hasCapture() { return false; }
    /// The game as it looks now. view is "game" or "scene".
    virtual Image capture(const std::string& /*view*/) { throw Error("this engine has no capture"); }

    virtual bool hasPlay() { return false; }
    virtual PlayState playState() { return {}; }
    virtual PlayState enterPlay() { return playState(); }
    virtual PlayState exitPlay() { return playState(); }
    virtual PlayState setPaused(bool /*paused*/) { return playState(); }
    /// Runs exactly this many frames while paused, then answers.
    virtual PlayState step(int /*frames*/) { return playState(); }

    virtual bool hasInput() { return false; }
    /// Returns how many events were dispatched; throw on one that cannot be.
    virtual int input(const std::vector<InputEvent>& /*events*/) { throw Error("this engine has no input"); }
};

// =====================================================================================================================
// Small things the wire needs: base64, SHA-1 (the WebSocket handshake), and PNG for captures.
// =====================================================================================================================

namespace detail {

inline std::string base64(const uint8_t* data, size_t n) {
    static const char* abc = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    std::string out;
    out.reserve((n + 2) / 3 * 4);
    for (size_t i = 0; i < n; i += 3) {
        uint32_t v = static_cast<uint32_t>(data[i]) << 16;
        if (i + 1 < n) v |= static_cast<uint32_t>(data[i + 1]) << 8;
        if (i + 2 < n) v |= data[i + 2];
        out += abc[(v >> 18) & 63];
        out += abc[(v >> 12) & 63];
        out += i + 1 < n ? abc[(v >> 6) & 63] : '=';
        out += i + 2 < n ? abc[v & 63] : '=';
    }
    return out;
}

inline std::vector<uint8_t> unbase64(const std::string& s) {
    auto val = [](char c) -> int {
        if (c >= 'A' && c <= 'Z') return c - 'A';
        if (c >= 'a' && c <= 'z') return c - 'a' + 26;
        if (c >= '0' && c <= '9') return c - '0' + 52;
        if (c == '+' || c == '-') return 62;
        if (c == '/' || c == '_') return 63;
        return -1;
    };
    std::vector<uint8_t> out;
    uint32_t acc = 0;
    int bits = 0;
    for (char c : s) {
        int v = val(c);
        if (v < 0) continue;
        acc = (acc << 6) | static_cast<uint32_t>(v);
        bits += 6;
        if (bits >= 8) {
            bits -= 8;
            out.push_back(static_cast<uint8_t>((acc >> bits) & 0xFF));
        }
    }
    return out;
}

inline std::vector<uint8_t> sha1(const std::string& message) {
    uint32_t h[5] = {0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476, 0xC3D2E1F0};
    std::vector<uint8_t> m(message.begin(), message.end());
    uint64_t bits = static_cast<uint64_t>(m.size()) * 8;
    m.push_back(0x80);
    while (m.size() % 64 != 56) m.push_back(0);
    for (int i = 7; i >= 0; i--) m.push_back(static_cast<uint8_t>(bits >> (i * 8)));
    auto rol = [](uint32_t v, int s) { return (v << s) | (v >> (32 - s)); };
    for (size_t chunk = 0; chunk < m.size(); chunk += 64) {
        uint32_t w[80];
        for (int i = 0; i < 16; i++)
            w[i] = (uint32_t(m[chunk + 4 * i]) << 24) | (uint32_t(m[chunk + 4 * i + 1]) << 16) |
                   (uint32_t(m[chunk + 4 * i + 2]) << 8) | uint32_t(m[chunk + 4 * i + 3]);
        for (int i = 16; i < 80; i++) w[i] = rol(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1);
        uint32_t a = h[0], b = h[1], c = h[2], d = h[3], e = h[4];
        for (int i = 0; i < 80; i++) {
            uint32_t f, k;
            if (i < 20) { f = (b & c) | (~b & d); k = 0x5A827999; }
            else if (i < 40) { f = b ^ c ^ d; k = 0x6ED9EBA1; }
            else if (i < 60) { f = (b & c) | (b & d) | (c & d); k = 0x8F1BBCDC; }
            else { f = b ^ c ^ d; k = 0xCA62C1D6; }
            uint32_t t = rol(a, 5) + f + e + k + w[i];
            e = d; d = c; c = rol(b, 30); b = a; a = t;
        }
        h[0] += a; h[1] += b; h[2] += c; h[3] += d; h[4] += e;
    }
    std::vector<uint8_t> out;
    for (uint32_t v : h)
        for (int i = 3; i >= 0; i--) out.push_back(static_cast<uint8_t>(v >> (i * 8)));
    return out;
}

inline uint32_t crc32(const uint8_t* data, size_t n, uint32_t crc = 0) {
    // A function-local static: built once, safely, whichever thread captures first.
    static const std::array<uint32_t, 256> table = [] {
        std::array<uint32_t, 256> t{};
        for (uint32_t i = 0; i < 256; i++) {
            uint32_t c = i;
            for (int k = 0; k < 8; k++) c = c & 1 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }();
    crc = ~crc;
    for (size_t i = 0; i < n; i++) crc = table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
    return ~crc;
}

/// A PNG of RGBA pixels, stored without compression: a few lines of code instead of a deflate, and a capture of a
/// game window is a few megabytes at most. The server re-encodes it as a JPEG for the AI anyway.
inline std::vector<uint8_t> png(const Image& image) {
    if (image.width <= 0 || image.height <= 0 || image.rgba.size() < size_t(image.width) * size_t(image.height) * 4)
        throw Error("capture: the image is empty or smaller than width x height x 4");
    std::vector<uint8_t> out = {0x89, 'P', 'N', 'G', '\r', '\n', 0x1A, '\n'};
    auto be32 = [](std::vector<uint8_t>& v, uint32_t x) {
        v.push_back(uint8_t(x >> 24)); v.push_back(uint8_t(x >> 16)); v.push_back(uint8_t(x >> 8)); v.push_back(uint8_t(x));
    };
    auto chunk = [&](const char* type, const std::vector<uint8_t>& data) {
        be32(out, static_cast<uint32_t>(data.size()));
        std::vector<uint8_t> body(type, type + 4);
        body.insert(body.end(), data.begin(), data.end());
        out.insert(out.end(), body.begin(), body.end());
        be32(out, crc32(body.data(), body.size()));
    };
    std::vector<uint8_t> ihdr;
    be32(ihdr, static_cast<uint32_t>(image.width));
    be32(ihdr, static_cast<uint32_t>(image.height));
    ihdr.insert(ihdr.end(), {8, 6, 0, 0, 0}); // 8 bits, RGBA, deflate, no filter, no interlace
    chunk("IHDR", ihdr);

    // The raw scanlines (filter 0 before each), in stored deflate blocks of at most 65535 bytes, inside zlib.
    std::vector<uint8_t> raw;
    size_t stride = size_t(image.width) * 4;
    raw.reserve((stride + 1) * size_t(image.height));
    for (int y = 0; y < image.height; y++) {
        raw.push_back(0);
        raw.insert(raw.end(), image.rgba.begin() + y * stride, image.rgba.begin() + (y + 1) * stride);
    }
    std::vector<uint8_t> z = {0x78, 0x01};
    for (size_t pos = 0; pos < raw.size() || pos == 0; ) {
        size_t len = (std::min)(size_t(65535), raw.size() - pos);
        bool last = pos + len >= raw.size();
        z.push_back(last ? 1 : 0);
        z.push_back(uint8_t(len & 0xFF)); z.push_back(uint8_t(len >> 8));
        z.push_back(uint8_t(~len & 0xFF)); z.push_back(uint8_t((~len >> 8) & 0xFF));
        z.insert(z.end(), raw.begin() + pos, raw.begin() + pos + len);
        pos += len;
        if (last) break;
    }
    uint32_t a = 1, b = 0;
    for (uint8_t v : raw) { a = (a + v) % 65521; b = (b + a) % 65521; }
    be32(z, (b << 16) | a);
    chunk("IDAT", z);
    chunk("IEND", {});
    return out;
}

/// Half the size, each pixel the average of four.
inline Image halve(const Image& in) {
    Image out;
    out.width = (std::max)(1, in.width / 2);
    out.height = (std::max)(1, in.height / 2);
    out.rgba.resize(size_t(out.width) * out.height * 4);
    for (int y = 0; y < out.height; y++)
        for (int x = 0; x < out.width; x++)
            for (int c = 0; c < 4; c++) {
                auto at = [&](int xx, int yy) {
                    xx = (std::min)(xx, in.width - 1);
                    yy = (std::min)(yy, in.height - 1);
                    return int(in.rgba[(size_t(yy) * in.width + xx) * 4 + c]);
                };
                int sum = at(2 * x, 2 * y) + at(2 * x + 1, 2 * y) + at(2 * x, 2 * y + 1) + at(2 * x + 1, 2 * y + 1);
                out.rgba[(size_t(y) * out.width + x) * 4 + c] = static_cast<uint8_t>(sum / 4);
            }
    return out;
}

inline bool globMatch(const std::string& pattern, const std::string& text) {
    // Case-insensitive, '*' for any run of characters.
    size_t p = 0, t = 0, star = std::string::npos, mark = 0;
    auto eq = [](char a, char b) { return std::tolower(static_cast<unsigned char>(a)) == std::tolower(static_cast<unsigned char>(b)); };
    while (t < text.size()) {
        if (p < pattern.size() && pattern[p] == '*') { star = p++; mark = t; }
        else if (p < pattern.size() && eq(pattern[p], text[t])) { p++; t++; }
        else if (star != std::string::npos) { p = star + 1; t = ++mark; }
        else return false;
    }
    while (p < pattern.size() && pattern[p] == '*') p++;
    return p == pattern.size();
}

#ifdef _WIN32
using Socket = SOCKET;
constexpr Socket NoSocket = INVALID_SOCKET;
inline void closeSocket(Socket s) { closesocket(s); }
inline int processId() { return static_cast<int>(GetCurrentProcessId()); }
inline void setBlocking(Socket s, bool blocking) { u_long nb = blocking ? 0 : 1; ioctlsocket(s, FIONBIO, &nb); }
inline bool connectPending() { return WSAGetLastError() == WSAEWOULDBLOCK; }
inline bool interrupted() { return false; }
constexpr int SendFlags = 0;
struct NetStartup {
    NetStartup() { WSADATA d; WSAStartup(MAKEWORD(2, 2), &d); }
    ~NetStartup() { WSACleanup(); }
};
inline void netStartup() { static NetStartup once; }
#else
using Socket = int;
constexpr Socket NoSocket = -1;
inline void closeSocket(Socket s) { ::close(s); }
inline int processId() { return static_cast<int>(::getpid()); }
inline void setBlocking(Socket s, bool blocking) {
    int flags = fcntl(s, F_GETFL, 0);
    fcntl(s, F_SETFL, blocking ? (flags & ~O_NONBLOCK) : (flags | O_NONBLOCK));
}
inline bool connectPending() { return errno == EINPROGRESS; }
inline bool interrupted() { return errno == EINTR; }
// A send on a connection the bridge has closed raises SIGPIPE, which ends the process unless it is asked not to.
#ifdef MSG_NOSIGNAL
constexpr int SendFlags = MSG_NOSIGNAL;
#else
constexpr int SendFlags = 0;
#endif
inline void netStartup() {}
#endif

/// The client end of a WebSocket (RFC 6455), plain ws:// only: the bridge listens on 127.0.0.1.
class WebSocket {
public:
    ~WebSocket() { close(); }

    /// Connects and completes the handshake; on failure, why. A raised stop flag ends a connect still pending: on
    /// Windows a refused one takes about two seconds, which a destructor used to wait out.
    bool connect(const std::string& url, std::string& why, const std::atomic<bool>* stop = nullptr) {
        netStartup();
        if (url.rfind("ws://", 0) != 0) { why = "the bridge url must start with ws://"; return false; }
        std::string rest = url.substr(5);
        size_t slash = rest.find_first_of("/?"); // ws://127.0.0.1:8080?token=x has no "/" before its query
        std::string hostPort = slash == std::string::npos ? rest : rest.substr(0, slash);
        std::string target = slash == std::string::npos ? "/" : rest.substr(slash);
        if (target[0] == '?') target = "/" + target;
        // The port's colon is after an IPv6 host's brackets: in ws://[::1]/ the colons are the address's.
        size_t colon = hostPort.rfind(':');
        if (colon == std::string::npos || (hostPort.find(']') != std::string::npos && colon < hostPort.find(']'))) {
            why = "the bridge url needs a port";
            return false;
        }
        std::string host = hostPort.substr(0, colon), port = hostPort.substr(colon + 1);
        if (!host.empty() && host.front() == '[') host = host.substr(1, host.size() - 2);

        addrinfo hints{};
        hints.ai_family = AF_UNSPEC;
        hints.ai_socktype = SOCK_STREAM;
        addrinfo* found = nullptr;
        if (getaddrinfo(host.c_str(), port.c_str(), &hints, &found) != 0 || !found) { why = "cannot resolve " + host; return false; }
        Socket s = NoSocket;
        for (addrinfo* a = found; a; a = a->ai_next) {
            s = ::socket(a->ai_family, a->ai_socktype, a->ai_protocol);
            if (s == NoSocket) continue;
            if (connectWithin(s, a->ai_addr, static_cast<int>(a->ai_addrlen), stop)) break;
            closeSocket(s);
            s = NoSocket;
        }
        freeaddrinfo(found);
        if (s == NoSocket) { why = "nothing listens on " + hostPort + " (is aker-mcp remote running?)"; return false; }
        if (stop && stop->load()) { closeSocket(s); why = "stopped"; return false; }
        int one = 1;
        setsockopt(s, IPPROTO_TCP, TCP_NODELAY, reinterpret_cast<const char*>(&one), sizeof one);
#ifdef SO_NOSIGPIPE
        setsockopt(s, SOL_SOCKET, SO_NOSIGPIPE, reinterpret_cast<const char*>(&one), sizeof one); // macOS: no MSG_NOSIGNAL
#endif
        // A bridge that stops reading (its window full) must not hold the engine's main thread for ever.
#ifdef _WIN32
        DWORD sendTimeout = 10000;
        setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, reinterpret_cast<const char*>(&sendTimeout), sizeof sendTimeout);
#else
        timeval sendTimeout{10, 0};
        setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, reinterpret_cast<const char*>(&sendTimeout), sizeof sendTimeout);
#endif
        // The handshake's answer has ten seconds to come; the messages after it may take as long as they like.
        setReceiveTimeout(s, 10000);

        uint8_t nonce[16];
        std::random_device rd;
        for (auto& b : nonce) b = static_cast<uint8_t>(rd());
        std::string key = base64(nonce, sizeof nonce);
        std::string request = "GET " + target + " HTTP/1.1\r\nHost: " + hostPort +
                              "\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: " + key +
                              "\r\nSec-WebSocket-Version: 13\r\n\r\n";
        {
            std::lock_guard<std::mutex> lock(sendLock_);
            socket_ = s;
            live_ = s;
        }
        // A plug being destroyed may have raised the flag, and found nothing to interrupt, just before this socket was
        // set: it would otherwise wait out the handshake.
        if (stop && stop->load()) { close(); why = "stopped"; return false; }
        if (!sendAll(request.data(), request.size())) { why = "the bridge closed the connection"; close(); return false; }

        std::string response;
        char c;
        while (response.size() < 16384 && response.find("\r\n\r\n") == std::string::npos) {
            if (!recvAll(&c, 1)) break;
            response += c;
        }
        const bool complete = response.find("\r\n\r\n") != std::string::npos;
        if (response.rfind("HTTP/1.1 101", 0) != 0) {
            std::string status = response.substr(0, response.find("\r\n"));
            std::string body = complete ? response.substr(response.find("\r\n\r\n") + 4) : "";
            // The bridge says why in the body of a refusal; a server that keeps the connection open gets a second.
            if (complete) {
                setReceiveTimeout(socket_, 1000);
                char more[512];
                int n = ::recv(socket_, more, sizeof more, 0);
                if (n > 0) body.append(more, static_cast<size_t>(n));
            }
            why = "refused: " + (status.empty() ? std::string("no answer") : status) + (body.empty() ? "" : " (" + trim(body) + ")");
            close();
            return false;
        }
        // A 101 cut short (closed, or past 16 KB before its blank line): what follows would be read as frames.
        if (!complete) { why = "the bridge's handshake was cut short"; close(); return false; }
        auto expected = base64(sha1(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").data(), 20);
        if (!headerHas(response, "sec-websocket-accept", expected)) { why = "the bridge's handshake did not check out"; close(); return false; }
        setReceiveTimeout(socket_, 0);
        return true;
    }

    bool sendText(const std::string& text) { return sendFrame(0x1, text.data(), text.size()); }

    /// Blocks for the next text message; false when the connection ended.
    bool receive(std::string& message, size_t maxBytes = 64u * 1024u * 1024u) {
        message.clear();
        while (true) {
            uint8_t head[2];
            if (!recvAll(head, 2)) return false;
            bool fin = head[0] & 0x80;
            int opcode = head[0] & 0x0F;
            bool masked = head[1] & 0x80;
            uint64_t len = head[1] & 0x7F;
            if (len == 126) { uint8_t b[2]; if (!recvAll(b, 2)) return false; len = (uint64_t(b[0]) << 8) | b[1]; }
            else if (len == 127) { uint8_t b[8]; if (!recvAll(b, 8)) return false; len = 0; for (uint8_t x : b) len = (len << 8) | x; }
            uint8_t mask[4] = {0, 0, 0, 0};
            if (masked && !recvAll(mask, 4)) return false;
            // A control frame is 125 bytes at most (RFC 6455); only data counts toward the message's limit.
            if (opcode >= 0x8 ? len > 125 : (len > maxBytes || message.size() + len > maxBytes)) return false;
            std::string payload(static_cast<size_t>(len), '\0');
            if (len && !recvAll(&payload[0], static_cast<size_t>(len))) return false;
            if (masked) for (size_t i = 0; i < payload.size(); i++) payload[i] ^= static_cast<char>(mask[i % 4]);
            switch (opcode) {
                case 0x8: sendFrame(0x8, payload.data(), (std::min)(payload.size(), size_t(2))); return false; // close
                case 0x9: sendFrame(0xA, payload.data(), payload.size()); continue;                         // ping
                case 0xA: continue;                                                                         // pong
                case 0x0: case 0x1: case 0x2:
                    message += payload;
                    if (fin) return true;
                    continue;
                default: return false;
            }
        }
    }

    void close() {
        std::lock_guard<std::mutex> lock(sendLock_);
        live_ = NoSocket;
        if (socket_ != NoSocket) {
#ifdef _WIN32
            ::shutdown(socket_, SD_BOTH);
#else
            ::shutdown(socket_, SHUT_RDWR);
#endif
            closeSocket(socket_);
            socket_ = NoSocket;
        }
    }

    /// Unblocks a receive() on another thread without freeing the socket under it. Without the send lock: a send
    /// stuck on a bridge that stopped reading holds it, and a destructor would have waited out the send's timeout.
    void interrupt() {
        Socket s = live_.load();
        if (s != NoSocket) {
#ifdef _WIN32
            ::shutdown(s, SD_BOTH);
#else
            ::shutdown(s, SHUT_RDWR);
#endif
        }
    }

private:
    Socket socket_ = NoSocket;
    std::atomic<Socket> live_{NoSocket}; // socket_, for interrupt() to read without the lock
    std::mutex sendLock_;

    static void setReceiveTimeout(Socket s, int ms) {
#ifdef _WIN32
        DWORD t = static_cast<DWORD>(ms);
        setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&t), sizeof t);
#else
        timeval t{ms / 1000, (ms % 1000) * 1000};
        setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&t), sizeof t);
#endif
    }

    static std::string trim(std::string s) {
        while (!s.empty() && (s.back() == '\r' || s.back() == '\n' || s.back() == ' ' || s.back() == '\t')) s.pop_back();
        return s;
    }

    static bool headerHas(const std::string& response, const std::string& name, const std::string& value) {
        size_t pos = 0;
        while ((pos = response.find("\r\n", pos)) != std::string::npos) {
            pos += 2;
            size_t colon = response.find(':', pos);
            size_t end = response.find("\r\n", pos);
            if (colon == std::string::npos || end == std::string::npos || colon > end) continue;
            std::string key = response.substr(pos, colon - pos);
            std::transform(key.begin(), key.end(), key.begin(), [](unsigned char ch) { return static_cast<char>(std::tolower(ch)); });
            std::string v = response.substr(colon + 1, end - colon - 1);
            while (!v.empty() && (v.front() == ' ' || v.front() == '\t')) v.erase(v.begin());
            if (key == name && trim(v) == value) return true;
        }
        return false;
    }

    bool sendFrame(int opcode, const char* data, size_t len) {
        std::vector<uint8_t> frame;
        frame.push_back(static_cast<uint8_t>(0x80 | opcode));
        if (len < 126) frame.push_back(static_cast<uint8_t>(0x80 | len));
        else if (len < 65536) { frame.push_back(0x80 | 126); frame.push_back(uint8_t(len >> 8)); frame.push_back(uint8_t(len)); }
        else { frame.push_back(0x80 | 127); for (int i = 7; i >= 0; i--) frame.push_back(uint8_t(uint64_t(len) >> (i * 8))); }
        static thread_local std::mt19937 rng{std::random_device{}()};
        uint8_t mask[4];
        for (auto& m : mask) m = static_cast<uint8_t>(rng());
        frame.insert(frame.end(), mask, mask + 4);
        size_t at = frame.size();
        frame.insert(frame.end(), data, data + len);
        for (size_t i = 0; i < len; i++) frame[at + i] ^= mask[i % 4];
        std::lock_guard<std::mutex> lock(sendLock_);
        if (sendAll(frame.data(), frame.size())) return true;
        // Half a frame may have gone: anything sent after it would be read as the rest of it. The connection ends
        // here (the reader sees it, and the plug connects again).
        if (socket_ != NoSocket) {
#ifdef _WIN32
            ::shutdown(socket_, SD_BOTH);
#else
            ::shutdown(socket_, SHUT_RDWR);
#endif
        }
        return false;
    }

    /// Connects without blocking, checking the stop flag every 100 ms; gives up after 5 s.
    static bool connectWithin(Socket s, const sockaddr* address, int length, const std::atomic<bool>* stop) {
        setBlocking(s, false);
        bool ok = ::connect(s, address, length) == 0;
        if (!ok && connectPending()) {
            for (int waited = 0; waited < 5000 && !(stop && stop->load()); waited += 100) {
#ifdef _WIN32
                // Winsock's fd_set is a list of sockets, not a bitmap: no limit on the handle's value.
                fd_set writable, failed;
                FD_ZERO(&writable);
                FD_ZERO(&failed);
                FD_SET(s, &writable);
                FD_SET(s, &failed);
                timeval tick{0, 100000};
                int ready = ::select(0, nullptr, &writable, &failed, &tick);
                bool done = ready > 0 && FD_ISSET(s, &writable) && !FD_ISSET(s, &failed);
#else
                // poll, not select: an engine with a thousand files open gets a descriptor past FD_SETSIZE, and FD_SET
                // on it writes outside the fd_set.
                pollfd waiting{s, POLLOUT, 0};
                int ready = ::poll(&waiting, 1, 100);
                bool done = ready > 0 && (waiting.revents & POLLOUT) && !(waiting.revents & (POLLERR | POLLHUP));
#endif
                if (ready < 0 && !interrupted()) break;
                if (ready <= 0) continue;
                int error = 0;
                socklen_t size = sizeof error;
                getsockopt(s, SOL_SOCKET, SO_ERROR, reinterpret_cast<char*>(&error), &size);
                ok = error == 0 && done;
                break;
            }
        }
        setBlocking(s, true);
        return ok;
    }

    bool sendAll(const void* data, size_t n) {
        const char* p = static_cast<const char*>(data);
        while (n > 0) {
            if (socket_ == NoSocket) return false;
            int sent = ::send(socket_, p, static_cast<int>((std::min)(n, size_t(1) << 20)), SendFlags);
            if (sent < 0 && interrupted()) continue;
            if (sent <= 0) return false;
            p += sent;
            n -= static_cast<size_t>(sent);
        }
        return true;
    }

    bool recvAll(void* data, size_t n) {
        char* p = static_cast<char*>(data);
        while (n > 0) {
            if (socket_ == NoSocket) return false;
            int got = ::recv(socket_, p, static_cast<int>((std::min)(n, size_t(1) << 20)), 0);
            if (got < 0 && interrupted()) continue;
            if (got <= 0) return false;
            p += got;
            n -= static_cast<size_t>(got);
        }
        return true;
    }
};

/// "material.color.r" as ["material", "color", "r"].
inline std::vector<std::string> splitDots(const std::string& s) {
    std::vector<std::string> parts;
    size_t start = 0;
    while (true) {
        size_t dot = s.find('.', start);
        parts.push_back(s.substr(start, dot == std::string::npos ? std::string::npos : dot - start));
        if (dot == std::string::npos) break;
        start = dot + 1;
    }
    return parts;
}

inline std::string joinDots(const std::vector<std::string>& parts, size_t from, size_t to) {
    std::string out;
    for (size_t i = from; i < to; i++) { if (i > from) out += '.'; out += parts[i]; }
    return out;
}

} // namespace detail

inline std::vector<NodeInfo> Engine::query(const Query& q) {
    std::vector<NodeInfo> out;
    // The default knows no tags (and no inactive nodes): a tag matches nothing here, instead of being ignored and
    // matching the whole scene. An engine with tags overrides query.
    if (!q.tag.empty()) return out;
    std::vector<NodeInfo> stack = roots();
    std::reverse(stack.begin(), stack.end());
    int guard = 0;
    while (!stack.empty() && static_cast<int>(out.size()) < q.max && guard++ < 1000000) {
        NodeInfo n = stack.back();
        stack.pop_back();
        bool nameOk = q.name.empty() || detail::globMatch(q.name, n.name);
        bool typeOk = q.type.empty() || q.type == n.type;
        if (nameOk && typeOk) out.push_back(n);
        auto kids = children(n.path);
        for (auto it = kids.rbegin(); it != kids.rend(); ++it) stack.push_back(*it);
    }
    return out;
}

// =====================================================================================================================
// Plug: the connection to the bridge, and the engine's answers.
// =====================================================================================================================

struct PlugOptions {
    std::string url;     // what `aker-mcp remote` printed: ws://127.0.0.1:<port>/?token=...
    std::string engine;  // a plain name: letters, digits, spaces and . _ + - ("MyEngine")
    std::string version;
    std::string project; // the project folder, if there is one
    std::string window;  // a substring of the engine window's title, for OS-level fallbacks
};

class Plug {
public:
    Plug(Engine& engine, PlugOptions options) : engine_(engine), options_(std::move(options)) {
        // Winsock started here, before the plug's own thread: a plug with static lifetime then outlives it, and
        // WSACleanup does not run before ~Plug.
        detail::netStartup();
        if (options_.engine.empty()) options_.engine = "C++ engine";
        if (options_.version.empty()) options_.version = "0";
        // The engine is asked what it has now, on the thread that created the plug: its main thread.
        hasCapture_ = engine_.hasCapture();
        hasPlay_ = engine_.hasPlay();
        hasInput_ = engine_.hasInput();
        language_ = engine_.language();
        thread_ = std::thread([this] { run(); });
    }

    ~Plug() {
        stopping_ = true;
        socket_.interrupt();
        {
            std::lock_guard<std::mutex> lock(waitLock_);
            waitCv_.notify_all();
        }
        if (thread_.joinable()) thread_.join();
    }

    Plug(const Plug&) = delete;
    Plug& operator=(const Plug&) = delete;

    /// Answers what the bridge asked since the last call. Once a frame, on the engine's main thread: every Engine
    /// method runs from here. The bridge waits 10 s for a scene call, so a frame must not take longer than that.
    void update(int maxRequests = 64) {
        for (int i = 0; i < maxRequests; i++) {
            Pending pending;
            {
                std::lock_guard<std::mutex> lock(queueLock_);
                if (queue_.empty()) return;
                pending = std::move(queue_.front());
                queue_.pop_front();
            }
            Json& request = pending.request;
            const int connection = pending.connection;
            // The bridge stopped waiting for this one (a frame took longer than it gives): it has told the AI so, and
            // the AI may well ask again. Done now, a create or an input would happen twice.
            if (std::chrono::steady_clock::now() > pending.deadline) {
                log("warning", "dropped " + request["method"].text() + ": it was reached after the bridge had stopped waiting "
                               "(a frame longer than the bridge's timeout)");
                continue;
            }
            Json id = request["id"];
            Json reply = Json::object();
            reply["jsonrpc"] = "2.0";
            reply["id"] = id;
            try {
                reply["result"] = handle(request["method"].asString(), request["params"]);
            } catch (const std::exception& e) {
                Json error = Json::object();
                error["code"] = -32000;
                error["message"] = std::string(e.what());
                reply["error"] = error;
            }
            // The answer goes to the connection that asked, or nowhere: sent into the next one, it would land in the
            // middle of its handshake.
            std::lock_guard<std::mutex> lock(queueLock_);
            if (connection == connection_ && helloDone_) socket_.sendText(reply.dump());
        }
    }

    /// A line for get_console_logs: level is "error", "warning", "info" or "debug". From any thread.
    void log(const std::string& level, const std::string& message) {
        Json params = Json::object();
        params["level"] = level;
        std::string text = message;
        if (text.size() > 4000) {
            size_t cut = 4000;
            while (cut > 0 && (static_cast<unsigned char>(text[cut]) & 0xC0) == 0x80) cut--; // not inside a character
            text.resize(cut);
        }
        params["message"] = text;
        Json note = Json::object();
        note["jsonrpc"] = "2.0";
        note["method"] = "log";
        note["params"] = params;
        std::lock_guard<std::mutex> lock(queueLock_);
        if (helloDone_) socket_.sendText(note.dump());
        else {
            pendingLogs_.push_back(note.dump());
            if (pendingLogs_.size() > 200) pendingLogs_.pop_front();
        }
    }

    bool connected() const { return helloDone_; }

    /// Why the last connection attempt failed, for the engine's own console.
    std::string lastError() const {
        std::lock_guard<std::mutex> lock(queueLock_);
        return lastError_;
    }

private:
    Engine& engine_;
    PlugOptions options_;
    bool hasCapture_ = false, hasPlay_ = false, hasInput_ = false;
    std::string language_;
    detail::WebSocket socket_;
    std::thread thread_;
    std::atomic<bool> stopping_{false};
    std::atomic<bool> helloDone_{false};
    struct Pending {
        int connection = 0;                              // the connection the request came on
        std::chrono::steady_clock::time_point deadline;  // when the bridge stops waiting for it
        Json request;
    };
    mutable std::mutex queueLock_;
    std::deque<Pending> queue_;
    int connection_ = 0;
    std::deque<std::string> pendingLogs_;
    std::string lastError_;
    std::mutex waitLock_;
    std::condition_variable waitCv_;

    Json hello() const {
        Json caps = Json::array();
        caps.push("evaluate");
        if (!language_.empty()) caps.push("execute");
        if (hasCapture_) caps.push("capture");
        if (hasPlay_) caps.push("play");
        if (hasInput_) caps.push("input");
        Json p = Json::object();
        p["protocol"] = 1;
        p["engine"] = options_.engine;
        p["version"] = options_.version;
        p["language"] = language_.empty() ? std::string("path") : language_;
        p["capabilities"] = caps;
        if (!options_.project.empty()) p["project"] = options_.project;
        if (!options_.window.empty()) p["window"] = options_.window;
        p["pid"] = detail::processId();
        return p;
    }

    void wait(int ms) {
        std::unique_lock<std::mutex> lock(waitLock_);
        waitCv_.wait_for(lock, std::chrono::milliseconds(ms), [this] { return stopping_.load(); });
    }

    void run() {
        int retry = 500;
        while (!stopping_) {
            std::string why;
            {
                std::lock_guard<std::mutex> lock(queueLock_);
                connection_++;
            }
            if (!socket_.connect(options_.url, why, &stopping_)) {
                { std::lock_guard<std::mutex> lock(queueLock_); lastError_ = why; }
                wait(retry);
                retry = (std::min)(retry * 2, 5000);
                continue;
            }
            retry = 500;
            Json request = Json::object();
            request["jsonrpc"] = "2.0";
            request["id"] = "hello";
            request["method"] = "hello";
            request["params"] = hello();
            socket_.sendText(request.dump());

            std::string text;
            bool refused = false;
            while (!stopping_ && socket_.receive(text)) {
                // Nothing a message holds may end this thread: an exception out of it would end the engine.
                try {
                    Json parsed = Json::parse(text);
                    const Json& m = parsed;
                    if (!m.isObject()) continue;
                    if (!m.has("method")) {
                        if (m["id"] == Json("hello")) {
                            std::lock_guard<std::mutex> lock(queueLock_);
                            if (m.has("error")) {
                                lastError_ = "the bridge refused the hello: " + m["error"]["message"].text();
                                refused = true; // a hello the bridge refuses will be refused again
                                break;
                            }
                            helloDone_ = true;
                            while (!pendingLogs_.empty() && socket_.sendText(pendingLogs_.front())) pendingLogs_.pop_front();
                            pendingLogs_.clear(); // a send failed: the connection is ending, and so are these
                        }
                        continue;
                    }
                    if (!m["method"].isString() || m["id"].isNull()) continue;
                    Pending pending;
                    pending.deadline = std::chrono::steady_clock::now() + timeoutOf(m["method"].asString(), m["params"]);
                    pending.request = std::move(parsed);
                    std::lock_guard<std::mutex> lock(queueLock_);
                    if (queue_.size() >= 1000) {
                        // An engine that has stopped calling update(): refused at once rather than piled up for ever.
                        Json refusal = Json::object();
                        refusal["jsonrpc"] = "2.0";
                        // From the request kept: parsed (and m, which refers to it) was moved into it above.
                        refusal["id"] = static_cast<const Json&>(pending.request)["id"];
                        Json error = Json::object();
                        error["code"] = -32000;
                        error["message"] = "the engine is not answering: a thousand requests are waiting for its update()";
                        refusal["error"] = error;
                        socket_.sendText(refusal.dump());
                        continue;
                    }
                    pending.connection = connection_;
                    queue_.push_back(std::move(pending));
                } catch (const std::exception&) {
                    continue;
                }
            }
            if (refused) stopping_ = true;
            {
                // Requests of a connection that ended have nobody to answer to: gone with it, under the same lock.
                std::lock_guard<std::mutex> lock(queueLock_);
                helloDone_ = false;
                queue_.clear();
            }
            socket_.close();
            if (!stopping_) wait(retry);
        }
    }

    /// How long the bridge waits for a method (Server/Remote/RemoteEngine.cs), less a little: past it, nobody is waiting.
    static std::chrono::milliseconds timeoutOf(const std::string& method, const Json& params) {
        using std::chrono::milliseconds;
        if (method == "execute" || method == "evaluate") {
            double ms = params["timeoutMs"].isNumber() ? params["timeoutMs"].asNumber() : 5000;
            return milliseconds(static_cast<long long>((std::min)((std::max)(ms, 0.0), 3600000.0)) + 4750);
        }
        if (method == "capture" || method.rfind("play.", 0) == 0 || method.rfind("input.", 0) == 0 || method.rfind("import.", 0) == 0)
            return milliseconds(19750);
        return milliseconds(9750);
    }

    static int clampInt(double v, int lo, int hi) {
        if (!(v >= lo)) return lo; // NaN too
        if (v > hi) return hi;
        return static_cast<int>(v);
    }

    static Json nodeJson(const NodeInfo& n) {
        Json j = Json::object();
        j["path"] = n.path;
        j["name"] = n.name.empty() ? n.path.substr(n.path.rfind('/') + 1) : n.name;
        j["type"] = n.type.empty() ? std::string("Node") : n.type;
        return j;
    }

    static Json nodeList(const std::vector<NodeInfo>& list) {
        Json a = Json::array();
        for (auto& n : list) a.push(nodeJson(n));
        return a;
    }

    static Json playJson(const PlayState& s) {
        Json j = Json::object();
        j["supported"] = true;
        j["isPlaying"] = s.isPlaying;
        j["isPaused"] = s.isPaused;
        j["time"] = s.time;
        j["frameCount"] = s.frameCount;
        j["fps"] = s.fps;
        return j;
    }

    /// "position.y" read as the engine knows it: whole if it does, else the longest property it has, and the rest of
    /// the way inside its JSON value.
    Json getDotted(const std::string& path, const std::string& property) {
        auto parts = detail::splitDots(property);
        std::string firstError;
        for (size_t cut = parts.size(); cut >= 1; cut--) {
            Json v;
            try {
                v = engine_.get(path, detail::joinDots(parts, 0, cut));
            } catch (const UnknownProperty& e) {
                // Not a name the engine knows: maybe the property it is part of is ("position" for "position.y").
                if (firstError.empty()) firstError = e.what();
                if (cut == 1) break;
                continue;
            }
            const Json* member = &v;
            for (size_t i = cut; i < parts.size(); i++) {
                if (!member->has(parts[i])) throw Error(path + ": '" + detail::joinDots(parts, 0, i + 1) + "' does not exist");
                member = &(*member)[parts[i]];
            }
            return *member;
        }
        throw UnknownProperty(firstError);
    }

    void setDotted(const std::string& path, const std::string& property, const Json& value) {
        try {
            engine_.set(path, property, value);
            return;
        } catch (const UnknownProperty& unknown) {
            auto parts = detail::splitDots(property);
            if (parts.size() < 2) throw;
            // Not a name the engine knows: read the property it is part of, change the member, write that back. Any
            // other refusal of the engine's propagates as it is.
            std::string parent = detail::joinDots(parts, 0, parts.size() - 1);
            Json v;
            try { v = getDotted(path, parent); } catch (const UnknownProperty&) { throw Error(unknown.what()); }
            if (!v.isObject() || !v.has(parts.back())) throw Error(unknown.what());
            v[parts.back()] = value;
            setDotted(path, parent, v);
        }
    }

    /// The default probe language: "/Player:position.y", a scene path and a property path. The last ':' divides them:
    /// a name may hold one, a property path does not.
    ProbeValue probe(const std::string& expression) {
        size_t colon = expression.rfind(':');
        if (colon == std::string::npos || colon == 0 || expression[0] != '/')
            return {Json(), "a probe on this engine is a scene path and a property path, e.g. \"/Player:position.y\""};
        try {
            return {getDotted(expression.substr(0, colon), expression.substr(colon + 1)), ""};
        } catch (const std::exception& e) {
            return {Json(), e.what()};
        }
    }

    Json handle(const std::string& method, const Json& p) {
        if (method == "scene.roots") return nodeList(engine_.roots());
        if (method == "scene.node") {
            auto n = engine_.node(p["path"].asString());
            return n ? nodeJson(*n) : Json();
        }
        if (method == "scene.children") return nodeList(engine_.children(p["path"].asString()));
        if (method == "scene.query") {
            Query q;
            if (p["type"].isString()) q.type = p["type"].asString();
            if (p["name"].isString()) q.name = p["name"].asString();
            if (p["tag"].isString()) q.tag = p["tag"].asString();
            if (p["max"].isNumber() && p["max"].asNumber() > 0) q.max = clampInt(p["max"].asNumber(), 1, 1000000);
            q.includeInactive = p["includeInactive"].isBool() && p["includeInactive"].asBool();
            return nodeList(engine_.query(q));
        }
        if (method == "scene.create") {
            auto text = [&](const char* k) { return p[k].isString() ? p[k].asString() : std::string(); };
            return nodeJson(engine_.create(text("type"), text("name"), text("parent")));
        }
        if (method == "scene.delete") return Json(engine_.remove(p["path"].asString(), !p["recursive"].isBool() || p["recursive"].asBool()));
        if (method == "scene.count") {
            Query all;
            all.max = 1000000;
            all.includeInactive = true;
            return Json(static_cast<double>(engine_.query(all).size()));
        }
        if (method == "node.properties") {
            Json a = Json::array();
            for (auto& prop : engine_.properties(p["path"].asString())) {
                Json j = Json::object();
                j["name"] = prop.name;
                j["type"] = prop.type.empty() ? std::string("any") : prop.type;
                j["canRead"] = true;
                j["canWrite"] = prop.canWrite;
                j["value"] = prop.value;
                a.push(j);
            }
            return a;
        }
        if (method == "node.methods") {
            Json a = Json::array();
            for (auto& m : engine_.methods(p["path"].asString())) {
                Json j = Json::object();
                j["name"] = m.name;
                j["returnType"] = m.returnType;
                Json params = Json::array();
                for (auto& par : m.parameters) {
                    Json pj = Json::object();
                    pj["name"] = par.first;
                    pj["type"] = par.second;
                    params.push(pj);
                }
                j["parameters"] = params;
                a.push(j);
            }
            return a;
        }
        if (method == "node.components") return Json::array();
        if (method == "node.get") return getDotted(p["path"].asString(), p["property"].asString());
        if (method == "node.set") { setDotted(p["path"].asString(), p["property"].asString(), p["value"]); return Json(); }
        if (method == "node.call") return engine_.call(p["path"].asString(), p["method"].asString(), p["args"].isArray() ? p["args"] : Json::array());

        if (method == "evaluate") {
            std::vector<std::string> expressions;
            if (p["expressions"].isArray())
                for (auto& e : p["expressions"].asArray()) expressions.push_back(e.text());
            std::vector<ProbeValue> values;
            if (language_.empty()) for (auto& e : expressions) values.push_back(probe(e));
            else values = engine_.evaluate(expressions);
            Json a = Json::array();
            for (size_t i = 0; i < expressions.size(); i++) {
                Json j = Json::object();
                if (i >= values.size()) j["error"] = "the engine gave no value for this expression";
                else if (!values[i].error.empty()) j["error"] = values[i].error;
                else j["value"] = values[i].value;
                a.push(j);
            }
            return a;
        }
        if (method == "execute") {
            Json r = Json::object();
            if (language_.empty()) {
                r["success"] = false;
                r["error"] = "this engine runs no code: read and change it with inspect, get_property, set_property and call_method; "
                             "its probes are a scene path and a property path, \"/Player:position.y\"";
                return r;
            }
            std::string output;
            try {
                Json value = engine_.execute(p["code"].text(), output);
                r["success"] = true;
                r["returnValue"] = value;
            } catch (const std::exception& e) {
                r["success"] = false;
                r["error"] = std::string(e.what());
            }
            if (!output.empty()) r["output"] = output;
            return r;
        }

        if (method == "capture") {
            if (!hasCapture_) throw Error("this engine has no capture");
            auto image = engine_.capture(p["view"].isString() ? p["view"].asString() : "game");
            if (image.width <= 0 || image.height <= 0 || image.rgba.size() < size_t(image.width) * size_t(image.height) * 4)
                throw Error("capture: the engine gave an image of " + std::to_string(image.width) + "x" + std::to_string(image.height) +
                            " with " + std::to_string(image.rgba.size()) + " bytes, not width x height x 4");
            // Uncompressed, a 5K frame is past the bridge's 64 MB a message once in base64: halved until it fits in
            // 2048x2048, which the server shrinks further for the AI anyway.
            while (image.width > 2048 || image.height > 2048) image = detail::halve(image);
            auto png = detail::png(image);
            Json r = Json::object();
            r["mime"] = "image/png";
            r["data"] = detail::base64(png.data(), png.size());
            return r;
        }

        if (method.rfind("play.", 0) == 0) {
            if (!hasPlay_) throw Error("this engine has no play mode");
            if (method == "play.state") return playJson(engine_.playState());
            if (method == "play.enter") return playJson(engine_.enterPlay());
            if (method == "play.exit") return playJson(engine_.exitPlay());
            if (method == "play.pause") return playJson(engine_.setPaused(!p["paused"].isBool() || p["paused"].asBool()));
            if (method == "play.step") return playJson(engine_.step(p["frames"].isNumber() ? clampInt(p["frames"].asNumber(), 1, 600) : 1));
        }

        if (method == "input.send") {
            if (!hasInput_) throw Error("this engine has no input");
            std::vector<InputEvent> events;
            if (p["events"].isArray()) {
                for (auto& e : p["events"].asArray()) {
                    InputEvent ev;
                    if (e["type"].isString()) ev.type = e["type"].asString();
                    if (e["key"].isString()) ev.key = e["key"].asString();
                    if (e["button"].isString()) ev.button = e["button"].asString();
                    if (e["action"].isString()) ev.action = e["action"].asString();
                    if (e["pressed"].isBool()) ev.pressed = e["pressed"].asBool();
                    if (e["x"].isNumber()) ev.x = e["x"].asNumber();
                    if (e["y"].isNumber()) ev.y = e["y"].asNumber();
                    if (e["holdMs"].isNumber()) ev.holdMs = e["holdMs"].asNumber();
                    events.push_back(ev);
                }
            }
            Json r = Json::object();
            try {
                r["dispatched"] = engine_.input(events);
                r["success"] = true;
            } catch (const std::exception& e) {
                r["success"] = false;
                r["error"] = std::string(e.what());
            }
            r["supported"] = true;
            return r;
        }

        throw Error("the C++ plug has no method " + method);
    }
};

} // namespace akermcp
