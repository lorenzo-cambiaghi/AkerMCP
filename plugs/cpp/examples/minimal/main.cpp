// A C++ "engine" small enough to read in one go, connected to AkerMCP through akermcp_plug.hpp: a side view with a
// player that runs (Left/Right) and jumps (Space), a ground and three coins. No window: it draws into a framebuffer
// that take_screenshot returns.
//
//   aker-mcp remote                      prints ws://127.0.0.1:<port>/?token=...
//   minimal ws://127.0.0.1:<port>/?token=...
#define _CRT_SECURE_NO_WARNINGS // getenv, read once at start
#include "../../akermcp_plug.hpp"

#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <map>
#include <set>
#include <string>
#include <thread>
#include <vector>

using akermcp::Error;
using akermcp::Json;

struct Entity {
    std::string name, type;
    double x = 0, y = 0, w = 1, h = 1; // centre and size, in world units
    std::string color = "#cccccc";
    bool visible = true;
    double speed = 0;
    int parent = -1;
    bool alive = true;
};

class Game : public akermcp::Engine {
public:
    Game() {
        add({"Ground", "Box", 0, -0.25, 16, 0.5, "#3a7d44"});
        player_ = add({"Player", "Box", -6, 0.5, 1, 1, "#f28c28", true, 5});
        int coins = add({"Coins", "Group", 0, 0, 0, 0, "#000000"});
        for (double x : {-1.0, 2.0, 5.0}) {
            Entity coin{"Coin", "Coin", x, 1.6, 0.4, 0.4, "#ffd23f"};
            coin.parent = coins;
            add(coin);
        }
    }

    akermcp::Plug* plug = nullptr;
    bool playing = true, paused = false;
    long long frames = 0;
    double time = 0;
    int score = 0;

    // ---- the game ---------------------------------------------------------------------------------------------------
    void tick(double dt) {
        Entity& p = entities_[player_];
        double dir = (held_.count("Right") ? 1 : 0) - (held_.count("Left") ? 1 : 0);
        p.x = std::max(-7.5, std::min(7.5, p.x + dir * p.speed * dt));
        vy_ -= 25 * dt;
        p.y = std::max(0.5, p.y + vy_ * dt);
        if (p.y <= 0.5) vy_ = 0;
        for (auto& e : entities_) {
            if (!e.alive || e.type != "Coin") continue;
            if (std::abs(e.x - p.x) < 0.7 && std::abs(e.y - p.y) < 0.7) {
                e.alive = false;
                score++;
                if (plug) plug->log("info", "coin picked, score " + std::to_string(score));
            }
        }
        frames++;
        time += dt;
    }

    /// Keys pressed with a hold are let go here, in the frame loop.
    void releaseDueKeys() {
        auto now = std::chrono::steady_clock::now();
        for (auto it = releaseAt_.begin(); it != releaseAt_.end();) {
            if (now >= it->second) { held_.erase(it->first); it = releaseAt_.erase(it); }
            else ++it;
        }
    }

    // ---- akermcp::Engine: the scene ---------------------------------------------------------------------------------
    std::vector<akermcp::NodeInfo> roots() override { return infos(childrenOf(-1)); }

    std::optional<akermcp::NodeInfo> node(const std::string& path) override {
        int i = find(path);
        if (i < 0) return std::nullopt;
        return info(i);
    }

    std::vector<akermcp::NodeInfo> children(const std::string& path) override { return infos(childrenOf(require(path))); }

    std::vector<akermcp::PropertyInfo> properties(const std::string& path) override {
        const Entity& e = entities_[require(path)];
        std::vector<akermcp::PropertyInfo> out = {
            {"name", "string", Json(e.name), false},
            {"position", "Vector2", vec(e.x, e.y)},
            {"size", "Vector2", vec(e.w, e.h)},
            {"color", "Color", Json(e.color)},
            {"visible", "boolean", Json(e.visible)},
        };
        if (e.speed > 0) out.push_back({"speed", "number", Json(e.speed)});
        return out;
    }

    // Whole properties only, for reading: "position.y" is left to the plug, which reads "position" and goes into it.
    // UnknownProperty, not Error, says "not a name I know": that is what lets the plug try the property it is part of.
    Json get(const std::string& path, const std::string& property) override {
        const Entity& e = entities_[require(path)];
        if (property == "name") return Json(e.name);
        if (property == "position") return vec(e.x, e.y);
        if (property == "size") return vec(e.w, e.h);
        if (property == "color") return Json(e.color);
        if (property == "visible") return Json(e.visible);
        if (property == "speed" && e.speed > 0) return Json(e.speed);
        throw akermcp::UnknownProperty(path + " has no property '" + property + "'");
    }

    void set(const std::string& path, const std::string& property, const Json& value) override {
        Entity& e = entities_[require(path)];
        if (property == "position") { e.x = value["x"].asNumber(); e.y = value["y"].asNumber(); return; }
        // A member the engine knows itself, with a rule of its own: its refusal is the answer, the plug does not go
        // round it through "position".
        if (property == "position.y") {
            double y = value.asNumber();
            if (y < e.h / 2) throw Error(path + ": position.y below " + std::to_string(e.h / 2) + " would be inside the ground");
            e.y = y;
            return;
        }
        if (property == "size") { e.w = value["x"].asNumber(); e.h = value["y"].asNumber(); return; }
        if (property == "color") {
            const std::string& c = value.asString();
            if (c.size() != 7 || c[0] != '#') throw Error("color is \"#rrggbb\"");
            e.color = c;
            return;
        }
        if (property == "visible") { e.visible = value.asBool(); return; }
        if (property == "speed" && e.speed > 0) { e.speed = value.asNumber(); return; }
        if (property == "name") throw Error("name is read-only here");
        throw akermcp::UnknownProperty(path + " has no property '" + property + "'");
    }

    std::vector<akermcp::MethodInfo> methods(const std::string& path) override {
        if (require(path) == player_) return {{"jump", "number", {{"height", "number"}}}};
        return {};
    }

    Json call(const std::string& path, const std::string& method, const Json& args) override {
        if (require(path) == player_ && method == "jump") {
            double height = args[0].isNumber() ? args[0].asNumber() : 2;
            vy_ = std::sqrt(2 * 25 * std::max(0.0, height));
            return Json(vy_);
        }
        return Engine::call(path, method, args);
    }

    akermcp::NodeInfo create(const std::string& type, const std::string& name, const std::string& parent) override {
        if (type != "Box" && type != "Group") throw Error("this engine makes a Box or a Group");
        Entity e{name.empty() ? type : name, type, 0, 1, type == "Box" ? 1.0 : 0.0, type == "Box" ? 1.0 : 0.0, "#88aaff"};
        e.parent = parent.empty() || parent == "/" ? -1 : require(parent);
        return info(add(e));
    }

    bool remove(const std::string& path, bool recursive) override {
        int i = require(path);
        if (i == player_) throw Error("the player cannot be deleted");
        for (int c : childrenOf(i)) {
            if (recursive) removeTree(c);
            else entities_[c].parent = entities_[i].parent;
        }
        entities_[i].alive = false;
        return true;
    }

    /// A node and everything under it: its grandchildren too, not left alive without a parent.
    void removeTree(int i) {
        for (int c : childrenOf(i)) removeTree(c);
        entities_[i].alive = false;
    }

    // ---- capture, play, input -----------------------------------------------------------------------------------
    bool hasCapture() override { return true; }
    akermcp::Image capture(const std::string&) override {
        akermcp::Image img;
        img.width = 320;
        img.height = 180;
        img.rgba.assign(size_t(img.width) * img.height * 4, 0);
        fill(img, 0, 0, img.width, img.height, "#10141c");
        for (size_t i = 0; i < entities_.size(); i++) {
            const Entity& e = entities_[i];
            if (!e.alive || !visibleInTree(static_cast<int>(i)) || e.w <= 0 || e.h <= 0) continue;
            // 20 pixels a unit, x from -8, y from -1 at the bottom.
            int x0 = int((e.x - e.w / 2 + 8) * 20), x1 = int((e.x + e.w / 2 + 8) * 20);
            int y0 = img.height - int((e.y + e.h / 2 + 1) * 20), y1 = img.height - int((e.y - e.h / 2 + 1) * 20);
            fill(img, x0, y0, x1, y1, e.color);
        }
        return img;
    }

    bool hasPlay() override { return true; }
    akermcp::PlayState playState() override {
        akermcp::PlayState s;
        s.isPlaying = playing;
        s.isPaused = paused;
        s.time = time;
        s.frameCount = frames;
        s.fps = playing && !paused ? 60 : 0;
        return s;
    }
    akermcp::PlayState enterPlay() override { playing = true; paused = false; return playState(); }
    akermcp::PlayState exitPlay() override { playing = false; paused = false; held_.clear(); releaseAt_.clear(); return playState(); }
    akermcp::PlayState setPaused(bool p) override { paused = p; return playState(); }
    akermcp::PlayState step(int n) override {
        for (int i = 0; i < std::max(1, std::min(n, 600)); i++) tick(1.0 / 60);
        return playState();
    }

    bool hasInput() override { return true; }
    int input(const std::vector<akermcp::InputEvent>& events) override {
        int n = 0;
        for (auto& ev : events) {
            if (ev.type != "key") throw Error("this engine takes key events only");
            static const std::set<std::string> known = {"Space", "Left", "Right"};
            if (!known.count(ev.key)) throw Error("this engine knows the keys Space, Left and Right, not '" + ev.key + "'");
            if (ev.pressed) {
                if (ev.key == "Space" && entities_[player_].y <= 0.5 + 1e-6) vy_ = 10;
                held_.insert(ev.key);
                if (ev.holdMs > 0)
                    releaseAt_[ev.key] = std::chrono::steady_clock::now() + std::chrono::milliseconds(static_cast<long long>(ev.holdMs));
            } else {
                held_.erase(ev.key);
                releaseAt_.erase(ev.key);
            }
            n++;
        }
        return n;
    }

private:
    std::vector<Entity> entities_;
    int player_ = -1;
    double vy_ = 0;
    std::set<std::string> held_;
    std::map<std::string, std::chrono::steady_clock::time_point> releaseAt_;

    int add(Entity e) {
        entities_.push_back(e);
        return static_cast<int>(entities_.size()) - 1;
    }

    static Json vec(double x, double y) {
        Json v = Json::object();
        v["x"] = x;
        v["y"] = y;
        return v;
    }

    std::vector<int> childrenOf(int parent) const {
        std::vector<int> out;
        for (size_t i = 0; i < entities_.size(); i++)
            if (entities_[i].alive && entities_[i].parent == parent) out.push_back(static_cast<int>(i));
        return out;
    }

    bool visibleInTree(int i) const {
        for (; i >= 0; i = entities_[i].parent) if (!entities_[i].visible) return false;
        return true;
    }

    /// AkerMCP's paths: names from the root, siblings that share a name as Name[i].
    std::string segment(int i) const {
        auto siblings = childrenOf(entities_[i].parent);
        int same = 0, index = 0;
        for (int s : siblings) {
            if (entities_[s].name != entities_[i].name) continue;
            if (s == i) index = same;
            same++;
        }
        return same > 1 ? entities_[i].name + "[" + std::to_string(index) + "]" : entities_[i].name;
    }

    std::string pathOf(int i) const {
        std::string path;
        for (; i >= 0; i = entities_[i].parent) path = "/" + segment(i) + path;
        return path;
    }

    int find(const std::string& path) const {
        if (path.empty() || path[0] != '/') return -1;
        int current = -1;
        size_t start = 1;
        while (start <= path.size()) {
            size_t slash = path.find('/', start);
            std::string seg = path.substr(start, slash == std::string::npos ? std::string::npos : slash - start);
            if (seg.empty()) break;
            int next = -1;
            for (int c : childrenOf(current)) {
                if (segment(c) == seg) { next = c; break; }
            }
            if (next < 0) // a bare name among several is the first
                for (int c : childrenOf(current)) if (entities_[c].name == seg) { next = c; break; }
            if (next < 0) return -1;
            current = next;
            if (slash == std::string::npos) break;
            start = slash + 1;
        }
        return current;
    }

    int require(const std::string& path) const {
        int i = find(path);
        if (i < 0) throw Error("No object at " + path);
        return i;
    }

    akermcp::NodeInfo info(int i) const { return {pathOf(i), entities_[i].name, entities_[i].type}; }

    std::vector<akermcp::NodeInfo> infos(const std::vector<int>& list) const {
        std::vector<akermcp::NodeInfo> out;
        for (int i : list) out.push_back(info(i));
        return out;
    }

    static void fill(akermcp::Image& img, int x0, int y0, int x1, int y1, const std::string& hex) {
        unsigned rgb = static_cast<unsigned>(std::strtoul(hex.c_str() + 1, nullptr, 16));
        for (int y = std::max(0, y0); y < std::min(img.height, y1); y++)
            for (int x = std::max(0, x0); x < std::min(img.width, x1); x++) {
                uint8_t* p = &img.rgba[(size_t(y) * img.width + x) * 4];
                p[0] = uint8_t(rgb >> 16); p[1] = uint8_t(rgb >> 8); p[2] = uint8_t(rgb); p[3] = 255;
            }
    }
};

int main(int argc, char** argv) {
    const char* url = argc > 1 ? argv[1] : std::getenv("AKER_MCP_URL");
    if (!url || !*url) {
        std::fprintf(stderr, "usage: minimal ws://127.0.0.1:<port>/?token=...   (the address aker-mcp remote prints)\n");
        return 2;
    }
    Game game;
    akermcp::PlugOptions options;
    options.url = url;
    options.engine = "MiniEngine";
    options.version = "0.1";
    akermcp::Plug plug(game, options);
    game.plug = &plug;
    std::printf("MiniEngine running; connecting to the bridge.\n");
    std::fflush(stdout);

    bool wasConnected = false;
    std::string lastError;
    auto next = std::chrono::steady_clock::now();
    while (true) {
        plug.update();
        game.releaseDueKeys();
        if (game.playing && !game.paused) game.tick(1.0 / 60);
        if (plug.connected() != wasConnected) {
            wasConnected = plug.connected();
            std::printf(wasConnected ? "connected\n" : "disconnected\n");
            std::fflush(stdout);
        }
        if (!wasConnected && plug.lastError() != lastError) {
            lastError = plug.lastError();
            std::printf("bridge: %s\n", lastError.c_str());
            std::fflush(stdout);
        }
        next += std::chrono::microseconds(16667);
        std::this_thread::sleep_until(next);
    }
}
