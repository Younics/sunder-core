#include <sunder.h>
#include <sunder_ui.h>
#include "common.h"

static int dispatch(const sunder_call *call, sunder_reply *reply) {
    if (call->operation != SUNDER_INVOKE && call->operation != SUNDER_STREAM) return lifecycle(call, reply);
    if (sunder_cancelled(call->context) || !call->metadata || !call->rpc) return 0;
    if (equal(call->method, L("forward"))) {
        sunder_result *result = sunder_invoke(call->rpc, L("remote"), L("other"), L("call"), call->request);
        sunder_host_error error;
        if (sunder_kind(call->request) == SUNDER_BOOL) {
            int ok = !sunder_ok(result) && sunder_result_host_error(result, &error) &&
                     !sunder_result_cancelled(result) && equal(error.kind, L("domain")) &&
                     equal(error.code, sunder_error_code(result)) && equal(error.code, L("example.rejected")) &&
                     error.possibly_dispatched && !error.retry_safe && sunder_count(error.details) == 2;
            sunder_free(result);
            return ok && sunder_write_bool(reply, 1) && sunder_kind(sunder_reply_value(reply)) == SUNDER_BOOL;
        }
        return sunder_propagate(reply, result);
    }
    if (equal(call->method, L("domain"))) return domain(call->context, reply);
    if (equal(call->method, L("files"))) return files(call->context);
    if (equal(call->method, L("withdraw"))) return sunder_report_generation_fault(call->context, L("fixture.failed"));
    if (equal(call->method, L("undeclared-domain"))) return sunder_domain(reply, L(UNDECLARED_CODE), L(UNDECLARED_MESSAGE), NULL);
    sunder_text message;
    if (!sunder_get_text(sunder_member(call->request, L("message")), &message)) return 0;
    if (equal(call->method, L("echo")) && equal(message, L(UNARY_MESSAGE))) {
        return sunder_propagate(reply, sunder_parse(call->context, L(UNARY_RESULT)));
    }
    if (equal(call->method, L("watch")) && equal(message, L(STREAM_MESSAGE))) {
        for (size_t i = 0; i < sizeof(events) / sizeof(events[0]); ++i) {
            sunder_result *item = sunder_parse(call->context, sunder_string(events[i], strlen(events[i])));
            int ok = sunder_emit(call->context, sunder_result_value(item));
            sunder_free(item);
            if (!ok) return 0;
        }
        return 1;
    }
    return 0;
}

int main(void) {
    if (!check_values() || SUNDER_ABI_VERSION != 1 || SUNDER_UI_ABI_VERSION != 1) return 1;
    return sunder_run_v1(L(REGISTRATION), dispatch);
}
