#include "greetings.sunder.h"

int handle_greet(greet_request request, sunder_reply *reply) {
    return sunder_write(reply, SUNDER_LITERAL("Hello from " SUNDER_PACKAGE_NAME ": "))
        && sunder_write(reply, request.name);
}
