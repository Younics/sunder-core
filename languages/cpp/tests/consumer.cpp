#include <sunder.hpp>
#include <sunder_ui.hpp>
#include "common.h"

static int dispatch(const sunder_call &call, sunder_reply *reply) {
    if (call.operation != SUNDER_INVOKE && call.operation != SUNDER_STREAM) return lifecycle(&call, reply);
    sunder::context ctx{call.context};
    sunder::rpc rpc{call.rpc};
    sunder::value request{call.request};
    auto method = sunder::view(call.method);
    if (ctx.cancelled() || !call.metadata) return 0;
    if (method == "forward") {
        auto result = rpc.invoke("remote", "other", "call", request);
        if (request.boolean()) {
            auto error = result.host();
            return !result && error && !result.cancelled() && error->kind == "domain" &&
                   error->code == result.error_code() && error->code == "example.rejected" &&
                   error->possibly_dispatched && !error->retry_safe && error->details.size() == 2 &&
                   sunder_write_bool(reply, 1);
        }
        return std::move(result).propagate(reply);
    }
    if (method == "domain") return domain(call.context, reply);
    if (method == "files") return files(call.context);
    if (method == "withdraw") return ctx.report_generation_fault("fixture.failed");
    if (method == "undeclared-domain") throw std::string(UNDECLARED_MESSAGE);
    if (method == "relay") {
        return rpc.subscribe("remote", "other", "watch", request, [&](sunder::value event) {
            if (event.string() == "pause") return bool(ctx.log(sunder::level::trace, "paused", "ready"));
            return ctx.emit(event);
        }).propagate(reply);
    }
    if (method == "scope") {
        return ctx.with_scope([&](sunder::rpc client) -> sunder::result {
            auto snapshot = client.discover("test.remote");
            auto remote = client.provider("remote");
            if (snapshot.data()["providers"][0].size() != remote.data().size()) throw 1;
            auto env = ctx.environment();
            auto path = std::string(env.data()["contentRoot"].string().value());
#ifdef _WIN32
            path += "\\input.bin";
#else
            path += "/input.bin";
#endif
            auto uploaded = client.register_content(path, "remote", "application/octet-stream", "input.bin");
            auto content = client.invoke("remote", "other", "call", uploaded.data());
            std::string bytes;
            auto done = client.read_content(content.data(), [&](sunder::bytes chunk) {
                bytes.append(reinterpret_cast<const char *>(chunk.data()), chunk.size());
                if (bytes != "content") return false;
                auto body = ctx.parse(R"({"size":7})");
                return bool(client.invoke("remote", "other", "commit", body.data()));
            });
            return done;
        }, {}, true).propagate(reply);
    }
    auto message = request["message"].string();
    if (method == "echo" && message == UNARY_MESSAGE) return ctx.parse(UNARY_RESULT).propagate(reply);
    if (method == "watch" && message == STREAM_MESSAGE) {
        for (const auto *event : events) {
            auto item = ctx.parse(event);
            if (!item || !ctx.emit(item.data())) return 0;
        }
        return 1;
    }
    return 0;
}

int main() {
    if (!check_values() || SUNDER_ABI_VERSION != 1 || SUNDER_UI_ABI_VERSION != 1) return 1;
    return sunder::run<dispatch>(REGISTRATION);
}
