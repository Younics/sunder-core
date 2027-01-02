#include "time.sunder.h"

int handle_score(score_request request, sunder_reply *reply) {
    return sunder_write_integer(reply, request.enabled && request.ratio == 0.5 && request.label.size
        ? request.item_count : 0);
}

int handle_scale(scale_request request, sunder_reply *reply) {
    return sunder_write_number(reply, request.factor * 2.0);
}

int handle_accept(accept_request request, sunder_reply *reply) {
    return sunder_write_bool(reply, request.value < 0);
}
