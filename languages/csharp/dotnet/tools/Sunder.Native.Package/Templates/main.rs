use crate::bindings::{GreetRequest, greet};
use sunder::ui::{Call, Client, Label, Result};

pub fn label(key: Label) -> &'static str {
    match key {
        Label::Heading => "Worker reply",
        Label::Placeholder => "Sunder App",
        Label::Action => "Say hello",
        Label::Pending => "Sending…",
    }
}

pub fn submit(client: Client, name: &str) -> bool {
    greet(client, GreetRequest { name })
}

pub fn on_greet(_call: Call, result: Result<&str>) -> &str {
    result.unwrap_or_default()
}
