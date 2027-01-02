use crate::bindings::{ScoreRequest, score};
use sunder::ui::{Call, Client, Label, Result};

pub fn label(_: Label) -> &'static str {
    "Scalar test"
}

pub fn submit(client: Client, label: &str) -> bool {
    score(client, ScoreRequest { label, item_count: -4, ratio: 0.5, enabled: true })
}

pub fn on_score(call: Call, result: Result<i64>) -> &'static str {
    if call.id() == 1 && result == Ok(-4) { "OK" } else { "invalid" }
}
