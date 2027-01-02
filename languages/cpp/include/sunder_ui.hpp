#ifndef SUNDER_UI_HPP
#define SUNDER_UI_HPP
#include "sunder_ui.h"

// Keep freestanding builds usable with Clang's wasm32-unknown-unknown target:
// neither a Wasm C++ standard library nor a WASI runtime is needed.
namespace sunder::ui {
using call = sunder_ui_call;
using status = sunder_ui_status;
using label = sunder_ui_label;
using value = sunder_ui_value;

struct text {
    const char *data{};
    size_t size{};
    constexpr text() noexcept = default;
    constexpr text(sunder_ui_text input) noexcept : data(input.data), size(input.size) {}
    template<size_t N>
    constexpr text(const char (&literal)[N]) noexcept : data(literal), size(N - 1) {}
    constexpr sunder_ui_text borrow() const noexcept { return {data, size}; }
};

class client {
    sunder_ui_client handle_;
public:
    explicit constexpr client(sunder_ui_client handle) noexcept : handle_(handle) {}
    client(const client &) = delete;
    client &operator=(const client &) = delete;
    call id() const noexcept { return handle_.call; }
    [[nodiscard]] bool submit(uint32_t method, const value *fields, size_t count) noexcept {
        auto current = handle_;
        handle_ = {};
        return sunder_ui_submit(current, method, fields, count) != 0;
    }
};

template<class T>
struct result {
    status state;
    T data;
    constexpr explicit operator bool() const noexcept { return state == SUNDER_UI_OK; }
};
} // namespace sunder::ui
#endif
