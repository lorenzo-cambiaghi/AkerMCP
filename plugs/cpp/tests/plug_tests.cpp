// The plug's own pieces, without a bridge: JSON both ways (whatever the C locale), the WebSocket client against a
// small server written here on the platform's own sockets, PNG, the capture's halving, glob, the default query.
// Exit code 0 when every check passes.
#include "../akermcp_plug.hpp"

#include <chrono>
#include <clocale>
#include <cstdio>
#include <string>
#include <thread>

static int failures = 0;

static void check(const char* label, bool ok, const std::string& detail = "") {
    std::printf("  [%s] %s%s%s\n", ok ? "PASS" : "FAIL", label, ok || detail.empty() ? "" : "  -- ", ok ? "" : detail.c_str());
    if (!ok) failures++;
}

static std::string dumpOrError(const std::string& text) {
    try { return akermcp::Json::parse(text).dump(); } catch (const std::exception& e) { return std::string("error: ") + e.what(); }
}

// ---- a WebSocket server of a few lines, for the client to talk to ---------------------------------------------------

using akermcp::detail::Socket;

static bool readAll(Socket s, void* data, size_t n) {
    char* p = static_cast<char*>(data);
    while (n > 0) {
        int got = ::recv(s, p, static_cast<int>(n), 0);
        if (got <= 0) return false;
        p += got;
        n -= static_cast<size_t>(got);
    }
    return true;
}

static void writeAll(Socket s, const std::string& bytes) { ::send(s, bytes.data(), static_cast<int>(bytes.size()), akermcp::detail::SendFlags); }

static std::string frame(int opcodeAndFin, const std::string& payload) {
    std::string f;
    f += static_cast<char>(opcodeAndFin);
    f += static_cast<char>(payload.size()); // short payloads only, unmasked: the server's direction
    return f + payload;
}

/// One masked frame from the client: its opcode and payload.
static bool readClientFrame(Socket s, int& opcode, std::string& payload) {
    unsigned char head[2];
    if (!readAll(s, head, 2)) return false;
    opcode = head[0] & 0x0F;
    size_t len = head[1] & 0x7F;
    if (len == 126) {
        unsigned char ext[2];
        if (!readAll(s, ext, 2)) return false;
        len = (size_t(ext[0]) << 8) | ext[1];
    }
    unsigned char mask[4];
    if (!(head[1] & 0x80) || !readAll(s, mask, 4)) return false;
    payload.assign(len, '\0');
    if (len && !readAll(s, &payload[0], len)) return false;
    for (size_t i = 0; i < len; i++) payload[i] ^= static_cast<char>(mask[i % 4]);
    return true;
}

int main() {
    using akermcp::Json;

    const std::string text = R"({"a":[1,2.5,"x\u00e9\ud83d\ude00",true,null],"b":{"c":-3,"d":"q\"uote\n"},"e":1e3})";
    std::string dumped = dumpOrError(text);
    check("JSON: parse and dump, escapes, \\u and surrogate pairs to UTF-8, integers without a decimal point",
          dumped == "{\"a\":[1,2.5,\"x\xc3\xa9\xf0\x9f\x98\x80\",true,null],\"b\":{\"c\":-3,\"d\":\"q\\\"uote\\n\"},\"e\":1000}", dumped);

    Json o = Json::object();
    o["x"] = 1.5;
    o["name"] = "Player";
    o["list"].push(Json(true));
    check("JSON: built in code, in insertion order", o.dump() == R"({"x":1.5,"name":"Player","list":[true]})", o.dump());

    std::string accepted;
    for (const char* bad : {"{", "[1,]", "{\"a\" 1}", "tru", "\"open", "1 2", "+1", "01", "1.", ".5", "-", "1e", "\"a\tb\""})
        if (dumpOrError(bad).rfind("error:", 0) != 0) accepted += std::string(bad) + " ";
    check("JSON: malformed text refused, numbers by JSON's own grammar, raw control characters in strings", accepted.empty(), accepted);

    check("JSON: a lone surrogate becomes U+FFFD, valid UTF-8", dumpOrError("\"\\ud800\"") == "\"\xef\xbf\xbd\"", dumpOrError("\"\\ud800\""));

    std::string shortest = Json(0.1).dump() + " " + Json(-0.0).dump() + " " + Json(1e21).dump() + " " + Json(0.30000000000000004).dump();
    check("JSON: numbers as the shortest text that reads back the same", shortest == "0.1 0 1e+21 0.30000000000000004", shortest);

    check("JSON: a number below the double's range reads as 0, one above it is refused",
          dumpOrError("[1e-400]") == "[0]" && dumpOrError("1e400").rfind("error:", 0) == 0, dumpOrError("[1e-400]") + " | " + dumpOrError("1e400"));

    bool wrongType = false;
    try { Json(3).asString(); } catch (const akermcp::Error& e) { wrongType = std::string(e.what()).find("expected a string") != std::string::npos; }
    check("JSON: reading the wrong type says what was expected", wrongType);

    // An engine may set a locale whose decimal separator is a comma; "1.5" must stay "1.5" both ways.
    const char* commaLocale = nullptr;
    for (const char* name : {"it-IT", "Italian_Italy.1252", "it_IT.UTF-8", "it_IT.utf8", "de_DE.UTF-8", "de_DE.utf8", "fr_FR.UTF-8"})
        if (std::setlocale(LC_ALL, name)) { commaLocale = name; break; }
    if (commaLocale) {
        std::string out = Json(1.5).dump() + " " + dumpOrError("[2.5,-0.25,3e-2]");
        std::setlocale(LC_ALL, "C");
        check("JSON: numbers are the same under a comma-decimal C locale", out == "1.5 [2.5,-0.25,0.03]", std::string(commaLocale) + ": " + out);
    } else {
        std::printf("  [SKIP] JSON under a comma-decimal C locale: this system has none installed\n");
    }

    // RFC 6455, section 1.3: the key "dGhlIHNhbXBsZSBub25jZQ==" is answered with "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=".
    auto digest = akermcp::detail::sha1(std::string("dGhlIHNhbXBsZSBub25jZQ==") + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11");
    auto accept = akermcp::detail::base64(digest.data(), digest.size());
    check("WebSocket: the handshake's accept value is RFC 6455's", accept == "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", accept);

    auto back = akermcp::detail::unbase64(akermcp::detail::base64(reinterpret_cast<const uint8_t*>("any carnal pleas"), 16));
    check("base64: there and back", std::string(back.begin(), back.end()) == "any carnal pleas");

    const uint8_t iend[] = {'I', 'E', 'N', 'D'};
    check("PNG: CRC-32 of IEND is 0xAE426082", akermcp::detail::crc32(iend, 4) == 0xAE426082u);

    akermcp::Image img;
    img.width = 300;
    img.height = 300; // 300*1201 bytes of scanlines: more than one stored deflate block
    img.rgba.assign(size_t(img.width) * img.height * 4, 200);
    auto png = akermcp::detail::png(img);
    bool signature = png.size() > 8 && png[0] == 0x89 && png[1] == 'P' && png[2] == 'N' && png[3] == 'G';
    bool ends = png.size() > 12 && std::string(png.end() - 8, png.end() - 4) == "IEND";
    check("PNG: signature, chunks, and data in several stored blocks", signature && ends && png.size() > size_t(300) * 1201,
          std::to_string(png.size()) + " bytes");

    akermcp::Image four;
    four.width = 4;
    four.height = 2;
    four.rgba = {0, 0, 0, 255, 100, 100, 100, 255, 10, 10, 10, 255, 30, 30, 30, 255,
                 200, 200, 200, 255, 100, 100, 100, 255, 50, 50, 50, 255, 70, 70, 70, 255};
    auto half = akermcp::detail::halve(four);
    check("capture: halving averages each 2x2", half.width == 2 && half.height == 1 && half.rgba[0] == 100 && half.rgba[4] == 40,
          std::to_string(half.width) + "x" + std::to_string(half.height));

    using akermcp::detail::globMatch;
    check("glob: '*' and case", globMatch("co*", "Coin") && globMatch("*in", "Coin") && !globMatch("Co", "Coin") && globMatch("*", ""));

    struct Tiny : akermcp::Engine {
        std::vector<akermcp::NodeInfo> roots() override { return {{"/A", "A", "Box"}, {"/B", "B", "Box"}}; }
        std::optional<akermcp::NodeInfo> node(const std::string&) override { return std::nullopt; }
        std::vector<akermcp::NodeInfo> children(const std::string&) override { return {}; }
        std::vector<akermcp::PropertyInfo> properties(const std::string&) override { return {}; }
        Json get(const std::string&, const std::string&) override { return Json(); }
        void set(const std::string&, const std::string&, const Json&) override {}
    } tiny;
    akermcp::Query tagged;
    tagged.tag = "Enemy";
    akermcp::Query byType;
    byType.type = "Box";
    check("query: the default finds by type, and a tag it cannot know matches nothing rather than everything",
          tiny.query(byType).size() == 2 && tiny.query(tagged).empty());

    // ---- the client against a server on this machine's own sockets ----------------------------------------------------
    akermcp::detail::netStartup();
    Socket server = ::socket(AF_INET, SOCK_STREAM, 0);
    sockaddr_in address{};
    address.sin_family = AF_INET;
    address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    address.sin_port = 0;
    ::bind(server, reinterpret_cast<sockaddr*>(&address), sizeof address);
    ::listen(server, 4);
    socklen_t size = sizeof address;
    ::getsockname(server, reinterpret_cast<sockaddr*>(&address), &size);
    const int port = ntohs(address.sin_port);

    std::string clientSaid, pongPayload;
    std::thread serverThread([&] {
        // First connection: the handshake, a message in two fragments with a ping between them, the client's answer, close.
        Socket c = ::accept(server, nullptr, nullptr);
        std::string request;
        char ch;
        while (request.find("\r\n\r\n") == std::string::npos && readAll(c, &ch, 1)) request += ch;
        size_t at = request.find("Sec-WebSocket-Key: ");
        std::string key = at == std::string::npos ? "" : request.substr(at + 19, request.find("\r\n", at) - at - 19);
        auto hash = akermcp::detail::sha1(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11");
        writeAll(c, "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " +
                        akermcp::detail::base64(hash.data(), hash.size()) + "\r\n\r\n");
        writeAll(c, frame(0x01, "hel") + frame(0x89, "pi") + frame(0x80, "lo"));
        int opcode = 0;
        std::string payload;
        if (readClientFrame(c, opcode, payload) && opcode == 0xA) pongPayload = payload;
        if (readClientFrame(c, opcode, payload) && opcode == 0x1) clientSaid = payload;
        writeAll(c, frame(0x88, std::string("\x03\xe8", 2)));
        readClientFrame(c, opcode, payload); // the close's echo
        akermcp::detail::closeSocket(c);
        // Second connection: refused, as the bridge refuses a wrong token.
        c = ::accept(server, nullptr, nullptr);
        request.clear();
        while (request.find("\r\n\r\n") == std::string::npos && readAll(c, &ch, 1)) request += ch;
        writeAll(c, "HTTP/1.1 401 Unauthorized\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\nwrong token\r\n");
        akermcp::detail::closeSocket(c);
        // Third connection: a 101 whose headers never end, the connection closed in their middle.
        c = ::accept(server, nullptr, nullptr);
        request.clear();
        while (request.find("\r\n\r\n") == std::string::npos && readAll(c, &ch, 1)) request += ch;
        writeAll(c, "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n");
        akermcp::detail::closeSocket(c);
    });

    akermcp::detail::WebSocket ws;
    std::string why, first;
    // No "/" before the query: the port is still the port.
    bool opened = ws.connect("ws://127.0.0.1:" + std::to_string(port) + "?token=x", why);
    bool gotFirst = opened && ws.receive(first);
    bool sent = gotFirst && ws.sendText("world");
    std::string none;
    bool closedByServer = sent && !ws.receive(none);
    ws.close();
    check("WebSocket: handshake, a fragmented message with a ping inside it answered by a pong, a reply, the server's close",
          opened && first == "hello" && pongPayload == "pi" && clientSaid == "world" && closedByServer,
          why + " | first=" + first + " pong=" + pongPayload + " said=" + clientSaid);

    akermcp::detail::WebSocket refusedWs;
    std::string refusal;
    bool refusedOpen = refusedWs.connect("ws://127.0.0.1:" + std::to_string(port) + "/?token=wrong", refusal);
    check("WebSocket: a refusal comes back with its status and the bridge's reason", !refusedOpen && refusal.find("401") != std::string::npos
          && refusal.find("wrong token") != std::string::npos, refusal);
    akermcp::detail::WebSocket cutWs;
    std::string cut;
    bool cutOpen = cutWs.connect("ws://127.0.0.1:" + std::to_string(port) + "/", cut);
    serverThread.join();
    // "cut short" where the bytes arrive; on a machine whose web filter (an antivirus's, a VPN's) holds back an HTTP
    // answer that never ends, no byte arrives and it is "no answer". Either way, no connection.
    check("WebSocket: a 101 whose headers are cut short is not a connection", !cutOpen, cut);
    akermcp::detail::closeSocket(server);

    // ---- a plug whose engine has stopped calling update(): past a thousand waiting requests, each is refused at once,
    // under its own id (the refusal used to read it from the request already moved into the queue, and sent null).
    {
        Socket queueServer = ::socket(AF_INET, SOCK_STREAM, 0);
        sockaddr_in qa{};
        qa.sin_family = AF_INET;
        qa.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        ::bind(queueServer, reinterpret_cast<sockaddr*>(&qa), sizeof qa);
        ::listen(queueServer, 1);
        socklen_t qsize = sizeof qa;
        ::getsockname(queueServer, reinterpret_cast<sockaddr*>(&qa), &qsize);
        std::string refusedId = "(none)";
        std::thread bridge([&] {
            Socket c = ::accept(queueServer, nullptr, nullptr);
            std::string request;
            char ch;
            while (request.find("\r\n\r\n") == std::string::npos && readAll(c, &ch, 1)) request += ch;
            size_t at = request.find("Sec-WebSocket-Key: ");
            std::string key = at == std::string::npos ? "" : request.substr(at + 19, request.find("\r\n", at) - at - 19);
            auto hash = akermcp::detail::sha1(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11");
            writeAll(c, "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " +
                            akermcp::detail::base64(hash.data(), hash.size()) + "\r\n\r\n");
            int opcode = 0;
            std::string payload;
            unsigned char head[2];
            // The hello may be longer than a short frame: read its length as the client wrote it.
            if (readAll(c, head, 2)) {
                size_t len = head[1] & 0x7F;
                if (len == 126) { unsigned char b[2]; readAll(c, b, 2); len = (size_t(b[0]) << 8) | b[1]; }
                unsigned char mask[4];
                readAll(c, mask, 4);
                payload.assign(len, '\0');
                if (len) readAll(c, &payload[0], len);
            }
            writeAll(c, frame(0x81, R"({"jsonrpc":"2.0","id":"hello","result":{"protocol":1}})"));
            std::string burst;
            for (int i = 1; i <= 1001; i++) burst += frame(0x81, "{\"jsonrpc\":\"2.0\",\"id\":" + std::to_string(i) + ",\"method\":\"scene.roots\",\"params\":{}}");
            writeAll(c, burst);
            for (int tries = 0; tries < 50 && refusedId == "(none)"; tries++) {
                if (!readClientFrame(c, opcode, payload)) break;
                if (payload.find("\"error\"") != std::string::npos) refusedId = akermcp::Json::parse(payload)["id"].dump();
            }
            akermcp::detail::closeSocket(c);
        });
        {
            akermcp::Plug plug(tiny, {"ws://127.0.0.1:" + std::to_string(ntohs(qa.sin_port)) + "/", "Queue", "0"});
            bridge.join(); // never calls plug.update(): the engine has stopped answering
        }
        akermcp::detail::closeSocket(queueServer);
        check("plug: past a thousand waiting requests, one is refused at once under its own id", refusedId == "1001", refusedId);
    }

    // Nothing listens on the port any more. A plug being destroyed raises its stop flag: the connect ends at once,
    // where on Windows a refused one used to take about two seconds.
    std::atomic<bool> stop{true};
    akermcp::detail::WebSocket nowhere;
    std::string nowhereWhy;
    auto started = std::chrono::steady_clock::now();
    bool connectedNowhere = nowhere.connect("ws://127.0.0.1:" + std::to_string(port) + "/", nowhereWhy, &stop);
    auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - started).count();
    check("WebSocket: a connect still pending ends at once when the plug is stopping", !connectedNowhere && ms < 1000,
          std::to_string(ms) + " ms");

    std::printf("\n%s\n", failures == 0 ? "all passed" : "FAILED");
    return failures == 0 ? 0 : 1;
}
