#ifndef SUNDER_HPP
#define SUNDER_HPP

#include "sunder.h"
#include <cstdint>
#include <memory>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <utility>

namespace sunder {
using bytes = std::span<const unsigned char>;
using text = std::string_view;

inline sunder_text borrow(text input) noexcept { return {input.data(), input.size()}; }
inline text view(sunder_text input) noexcept {
    return input.size ? text{input.data, input.size} : text{};
}
inline std::size_t scalar_count(text input) noexcept { return sunder_scalar_count(borrow(input)); }

// A borrowed view of the current call, event, or result. No allocation or
// implicit conversions between JSON types.
class value {
    const sunder_value *ptr_;
public:
    constexpr explicit value(const sunder_value *ptr = nullptr) noexcept : ptr_(ptr) {}
    const sunder_value *get() const noexcept { return ptr_; }
    int kind() const noexcept { return sunder_kind(ptr_); }
    std::size_t size() const noexcept { return sunder_count(ptr_); }
    value operator[](text key) const noexcept { return value{sunder_member(ptr_, borrow(key))}; }
    value operator[](std::size_t index) const noexcept { return value{sunder_item(ptr_, index)}; }
    std::optional<text> string() const noexcept {
        sunder_text out;
        if (sunder_get_text(ptr_, &out)) return view(out);
        return std::nullopt;
    }
    std::optional<bool> boolean() const noexcept {
        int out;
        if (sunder_get_bool(ptr_, &out)) return out != 0;
        return std::nullopt;
    }
    std::optional<std::int64_t> integer() const noexcept {
        std::int64_t out;
        if (sunder_get_integer(ptr_, &out)) return out;
        return std::nullopt;
    }
    std::optional<double> number() const noexcept {
        double out;
        if (sunder_get_number(ptr_, &out)) return out;
        return std::nullopt;
    }
};

struct host_error {
    text kind, code, message;
    value details;
    bool possibly_dispatched, retry_safe;
};

class [[nodiscard]] result {
    struct deleter { void operator()(sunder_result *p) const noexcept { sunder_free(p); } };
    std::unique_ptr<sunder_result, deleter> owned_;
public:
    explicit result(sunder_result *p) noexcept : owned_(p) {}
    explicit operator bool() const noexcept { return sunder_ok(owned_.get()) != 0; }
    value data() const & noexcept { return value{sunder_result_value(owned_.get())}; }
    value data() const && = delete;
    bytes binary() const & noexcept {
        auto b = sunder_result_bytes(owned_.get());
        return b.size ? bytes{b.data, b.size} : bytes{};
    }
    bytes binary() const && = delete;
    text error_code() const & noexcept { return view(sunder_error_code(owned_.get())); }
    text error_code() const && = delete;
    bool cancelled() const noexcept { return sunder_result_cancelled(owned_.get()) != 0; }
    std::optional<host_error> host() const & noexcept {
        sunder_host_error error;
        if (!sunder_result_host_error(owned_.get(), &error)) return std::nullopt;
        return host_error{view(error.kind), view(error.code), view(error.message), value{error.details},
                          error.possibly_dispatched != 0, error.retry_safe != 0};
    }
    std::optional<host_error> host() const && = delete;
    int propagate(sunder_reply *reply) && noexcept { return sunder_propagate(reply, owned_.release()); }
};

inline result object(std::span<const sunder_field> fields) noexcept {
    return result{sunder_object(fields.data(), fields.size())};
}
inline result serialize(value data) noexcept { return result{sunder_serialize(data.get())}; }

class rpc {
    const sunder_rpc *ptr_;
    template<class F>
    static int observe(void *state, const sunder_value *item) noexcept {
        try { return (*static_cast<F *>(state))(value{item}) ? 1 : 0; }
        catch (...) { return 0; }
    }
public:
    explicit rpc(const sunder_rpc *ptr) noexcept : ptr_(ptr) {}
    result discover(text contract) const noexcept {
        return result{sunder_discover(ptr_, borrow(contract))};
    }
    result provider(text endpoint) const noexcept {
        return result{sunder_provider(ptr_, borrow(endpoint))};
    }
    result report_invariant(text endpoint) const noexcept {
        return result{sunder_report_invariant(ptr_, borrow(endpoint))};
    }
    result invoke(text endpoint, text service, text method, value request) const noexcept {
        return result{sunder_invoke(ptr_, borrow(endpoint), borrow(service), borrow(method), request.get())};
    }
    template<class F>
    result subscribe(text endpoint, text service, text method, value request, F observer) const noexcept {
        return result{sunder_subscribe(ptr_, borrow(endpoint), borrow(service), borrow(method), request.get(),
                                      observe<F>, std::addressof(observer))};
    }
    template<class F>
    result watch(std::uint64_t revision, std::uint64_t sequence, F observer) const noexcept {
        return result{sunder_watch(ptr_, revision, sequence, observe<F>, std::addressof(observer))};
    }
    result register_content(text path, text endpoint, text media_type, text name,
                            std::uint8_t uses = 1, text expiry = {}) const noexcept {
        return result{sunder_register_content(ptr_, borrow(path), borrow(endpoint),
                      {borrow(media_type), borrow(name), borrow(expiry), uses})};
    }
    template<class F>
    result read_content(value reference, F reader) const noexcept {
        return result{sunder_read_content(ptr_, reference.get(), [](void *state, sunder_bytes chunk) noexcept {
            try { return (*static_cast<F *>(state))(bytes{chunk.data, chunk.size}) ? 1 : 0; }
            catch (...) { return 0; }
        }, std::addressof(reader))};
    }
};

enum class store { state = SUNDER_STATE, settings = SUNDER_SETTINGS, secrets = SUNDER_SECRETS };
enum class level { trace, debug, information, warning, error, critical };

class context {
    const sunder_context *ptr_;
public:
    explicit context(const sunder_context *ptr) noexcept : ptr_(ptr) {}
    bool cancelled() const noexcept { return sunder_cancelled(ptr_) != 0; }
    bool emit(value item) const noexcept { return sunder_emit(ptr_, item.get()) != 0; }
    bool report_generation_fault(text code) const noexcept {
        return sunder_report_generation_fault(ptr_, borrow(code)) != 0;
    }
    result environment() const noexcept { return result{sunder_environment(ptr_)}; }
    result parse(text json) const noexcept { return result{sunder_parse(ptr_, borrow(json))}; }
    result log(level severity, text name, text message, value attrs = value{}) const noexcept {
        return result{sunder_log(ptr_, static_cast<int>(severity), borrow(name), borrow(message), attrs.get())};
    }
    result get(store location, text key) const noexcept {
        return result{sunder_get(ptr_, static_cast<int>(location), borrow(key))};
    }
    result set(store location, text key, text data) const noexcept {
        return result{sunder_set(ptr_, static_cast<int>(location), borrow(key), borrow(data))};
    }
    result erase(store location, text key) const noexcept {
        return result{sunder_delete(ptr_, static_cast<int>(location), borrow(key))};
    }
    result stored_setting(text key) const noexcept { return result{sunder_stored_setting(ptr_, borrow(key))}; }
    result state_keys(text prefix = {}) const noexcept { return result{sunder_state_keys(ptr_, borrow(prefix))}; }
    result contains_state(text key) const noexcept { return result{sunder_contains_state(ptr_, borrow(key))}; }
    result read_file(text path) const noexcept { return result{sunder_read_file(ptr_, borrow(path))}; }
    result write_file(text path, bytes data) const noexcept {
        return result{sunder_write_file(ptr_, borrow(path), {data.data(), data.size()})};
    }
    result delete_file(text path) const noexcept { return result{sunder_delete_file(ptr_, borrow(path))}; }
    template<class F>
    result with_scope(F action, text deadline = {}, bool receiver_owned = false) const noexcept {
        return result{sunder_scope(ptr_, borrow(deadline), receiver_owned,
            [](void *state, const sunder_rpc *client, sunder_reply *reply) noexcept {
                try { return (*static_cast<F *>(state))(rpc{client}).propagate(reply); }
                catch (...) { return 0; }
            }, std::addressof(action))};
    }
};

// The exception boundary also covers argument and reply conversion.
template<auto Handle>
int run(text registration) noexcept {
    return sunder_run_v1(borrow(registration), [](const sunder_call *call, sunder_reply *reply) noexcept -> int {
        try { return Handle(*call, reply); }
        catch (...) { return 0; }
    });
}
} // namespace sunder
#endif
