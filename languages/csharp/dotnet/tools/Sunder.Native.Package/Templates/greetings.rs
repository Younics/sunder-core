use crate::{GreetRequest, PACKAGE_NAME};

pub fn greet(request: GreetRequest<'_>) -> String {
    format!("Hello from {PACKAGE_NAME}: {}", request.name)
}
