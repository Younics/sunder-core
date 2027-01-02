use crate::{AcceptRequest, ScaleRequest, ScoreRequest};

pub fn score(request: ScoreRequest<'_>) -> i64 {
    if request.enabled && request.ratio == 0.5 && !request.label.is_empty() {
        request.item_count
    } else {
        0
    }
}

pub fn scale(request: ScaleRequest) -> f64 {
    request.factor * 2.0
}

pub fn accept(request: AcceptRequest) -> bool {
    request.value < 0
}
