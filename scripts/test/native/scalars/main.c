#include "bindings.h"

sunder_ui_text label(sunder_ui_label key) {
    (void)key;
    return SUNDER_UI_LITERAL("Scalar test");
}

int submit(sunder_ui_client client, sunder_ui_text label) {
    return score(client, (score_request){label, -4, 0.5, 1});
}

sunder_ui_text on_score(sunder_ui_call call, sunder_ui_status status, int64_t result) {
    return call == 1 && status == SUNDER_UI_OK && result == -4 ? SUNDER_UI_LITERAL("OK") : SUNDER_UI_LITERAL("invalid");
}
