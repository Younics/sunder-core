#include "time.sunder.hpp"

int64_t score(ScoreRequest request) {
    return request.enabled && request.ratio == 0.5 && !request.label.empty() ? request.itemCount : 0;
}

double scale(ScaleRequest request) { return request.factor * 2.0; }
bool accept(AcceptRequest request) { return request.value < 0; }
