#include "bindings.h"

sunder_ui_text label(sunder_ui_label key) {
    switch (key) {
    case SUNDER_UI_HEADING: return SUNDER_UI_LITERAL("Worker reply");
    case SUNDER_UI_PLACEHOLDER: return SUNDER_UI_LITERAL("Sunder App");
    case SUNDER_UI_ACTION: return SUNDER_UI_LITERAL("Say hello");
    case SUNDER_UI_PENDING: return SUNDER_UI_LITERAL("Sending…");
    }
    return SUNDER_UI_LITERAL("");
}

int submit(sunder_ui_client client, sunder_ui_text name) {
    return greet(client, (greet_request){ .name = name });
}

sunder_ui_text on_greet(sunder_ui_call call, sunder_ui_status status, sunder_ui_text result) {
    (void)call;
    return status == SUNDER_UI_OK ? result : SUNDER_UI_LITERAL("");
}
