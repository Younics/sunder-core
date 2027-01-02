#include "bindings.hpp"

namespace ui = sunder::ui;

ui::text label(ui::label) { return "Scalar test"; }

bool submit(ui::client &client, ui::text label) {
    return score(client, ScoreRequest{label, -4, 0.5, true});
}

ui::text on_score(ui::call call, ui::result<int64_t> result) {
    return call == 1 && result && result.data == -4 ? ui::text{"OK"} : ui::text{"invalid"};
}
