#include "bindings.hpp"

namespace ui = sunder::ui;

ui::text label(ui::label key) {
    switch (key) {
    case SUNDER_UI_HEADING: return "Worker reply";
    case SUNDER_UI_PLACEHOLDER: return "Sunder App";
    case SUNDER_UI_ACTION: return "Say hello";
    case SUNDER_UI_PENDING: return "Sending…";
    }
    return "";
}

bool submit(ui::client &client, ui::text name) {
    return greet(client, GreetRequest{ .name = name });
}

ui::text on_greet(ui::call, ui::result<ui::text> result) {
    return result ? result.data : ui::text{};
}
