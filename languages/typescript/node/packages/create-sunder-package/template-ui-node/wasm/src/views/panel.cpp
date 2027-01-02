// The JavaScript adapter reads these UTF-8 strings directly from Wasm memory.
namespace {
constexpr const char* actions[] = {"Say hello", "Sending…"};
}

extern "C" {
const char* heading() noexcept { return "Worker reply"; }
const char* placeholder() noexcept { return "Sunder App"; }
const char* action(int busy) noexcept { return actions[busy != 0]; }
}
