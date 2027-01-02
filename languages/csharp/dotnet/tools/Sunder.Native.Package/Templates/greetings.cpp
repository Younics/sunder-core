#include "greetings.sunder.hpp"

std::string greet(GreetRequest request) {
    return std::string("Hello from " SUNDER_PACKAGE_NAME ": ").append(request.name);
}
