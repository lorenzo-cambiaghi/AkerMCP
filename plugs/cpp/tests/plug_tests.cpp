// The plug's own pieces, without a bridge: JSON both ways, the WebSocket handshake's hash, PNG, glob. Exit code 0 when
// every check passes.
#include "../akermcp_plug.hpp"

#include <cstdio>
#include <string>

static int failures = 0;

static void check(const char* label, bool ok, const std::string& detail = "") {
    std::printf("  [%s] %s%s%s\n", ok ? "PASS" : "FAIL", label, ok || detail.empty() ? "" : "  -- ", ok ? "" : detail.c_str());
    if (!ok) failures++;
}

int main() {
    using akermcp::Json;

    const std::string text = R"({"a":[1,2.5,"xé😀",true,null],"b":{"c":-3,"d":"q\"uote\n"},"e":1e3})";
    std::string dumped;
    try { dumped = Json::parse(text).dump(); } catch (const std::exception& e) { dumped = e.what(); }
    check("JSON: parse and dump, escapes, \\u and surrogate pairs to UTF-8, integers without a decimal point",
          dumped == "{\"a\":[1,2.5,\"x\xc3\xa9\xf0\x9f\x98\x80\",true,null],\"b\":{\"c\":-3,\"d\":\"q\\\"uote\\n\"},\"e\":1000}", dumped);

    Json o = Json::object();
    o["x"] = 1.5;
    o["name"] = "Player";
    o["list"].push(Json(true));
    check("JSON: built in code, in insertion order", o.dump() == R"({"x":1.5,"name":"Player","list":[true]})", o.dump());

    bool refused = false;
    for (const char* bad : {"{", "[1,]", "{\"a\" 1}", "tru", "\"open", "1 2"}) {
        try { Json::parse(bad); } catch (const akermcp::Error&) { refused = true; continue; }
        refused = false;
        check("JSON: malformed text refused", false, bad);
        break;
    }
    if (refused) check("JSON: malformed text refused", true);

    bool wrongType = false;
    try { Json(3).asString(); } catch (const akermcp::Error& e) { wrongType = std::string(e.what()).find("expected a string") != std::string::npos; }
    check("JSON: reading the wrong type says what was expected", wrongType);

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

    using akermcp::detail::globMatch;
    check("glob: '*' and case", globMatch("co*", "Coin") && globMatch("*in", "Coin") && !globMatch("Co", "Coin") && globMatch("*", ""));

    std::printf("\n%s\n", failures == 0 ? "all passed" : "FAILED");
    return failures == 0 ? 0 : 1;
}
