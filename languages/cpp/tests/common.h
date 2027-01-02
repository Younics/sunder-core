#ifndef TEST_COMMON_H
#define TEST_COMMON_H
#include "corpus.h"
#include <assert.h>
#include <string.h>

#define L SUNDER_LITERAL

static_assert(sizeof(sunder_text) == 16 && sizeof(sunder_bytes) == 16, "ABI v1 spans");
static_assert(sizeof(sunder_call) == 136 && offsetof(sunder_call, request) == 72 &&
              offsetof(sunder_call, key) == 120, "ABI v1 call");
static_assert(sizeof(sunder_field) == 56 && offsetof(sunder_field, integer) == 40, "ABI v1 field");
static_assert(sizeof(sunder_content_options) == 56 && sizeof(sunder_host_error) == 64, "ABI v1 results");

static int equal(sunder_text a, sunder_text b) {
    return a.size == b.size && (a.size == 0 || !memcmp(a.data, b.data, a.size));
}
static int consume(sunder_result *r) {
    int ok = sunder_ok(r);
    sunder_free(r);
    return ok;
}

static int migration(sunder_text key, sunder_reply *reply) {
    for (size_t i = 0; i < sizeof(actions) / sizeof(actions[0]); ++i) {
        const struct action *a = &actions[i];
        if (!equal(key, sunder_string(a->key, strlen(a->key)))) continue;
        const sunder_field fields[] = {
            {L("key"), SUNDER_STRING, key, 0, 0},
            {L("kind"), SUNDER_STRING, sunder_string(a->kind, strlen(a->kind)), 0, 0},
            {L("destinationKey"), a->destination ? (uint32_t)SUNDER_STRING : (uint32_t)SUNDER_NULL,
             sunder_string(a->destination, a->destination ? strlen(a->destination) : 0), 0, 0},
            {L("precedence"), SUNDER_INTEGER, L(""), a->precedence, 0},
        };
        return sunder_propagate(reply, sunder_object(fields, 4));
    }
    return 0;
}

static int lifecycle(const sunder_call *call, sunder_reply *reply) {
    const sunder_context *ctx = call->context;
    switch (call->operation) {
    case SUNDER_MIGRATION:
        return !ctx && !call->rpc && equal(call->store, L("state")) && migration(call->key, reply);
    case SUNDER_CANDIDATE:
    case SUNDER_COMMIT: {
        const sunder_field committed = {L("committed"), SUNDER_BOOL, L(""), call->operation == SUNDER_COMMIT, 0};
        sunder_result *attrs = sunder_object(&committed, 1);
        int ok = consume(sunder_log(ctx, SUNDER_INFORMATION, L("prepare"), L("starting"), sunder_result_value(attrs)));
        sunder_free(attrs);
        return ok;
    }
    case SUNDER_PREPARE_MIGRATIONS: {
        if (consume(sunder_set(ctx, SUNDER_STATE, L(DATA_KEY), L("private")))) return 0;
        if (!consume(sunder_get(ctx, SUNDER_STATE, L(DATA_KEY)))) return 0;
        sunder_result *keys = sunder_state_keys(ctx, L(""));
        const sunder_value *array = sunder_result_value(keys);
        sunder_text key;
        int ok = sunder_count(array) == 1 && sunder_get_text(sunder_item(array, 0), &key) && equal(key, L(DATA_KEY));
        sunder_free(keys);
        return ok;
    }
    case SUNDER_ACTIVATE: {
        if (!consume(sunder_set(ctx, SUNDER_STATE, L(DATA_KEY), L(DATA_VALUE)))) return 0;
        sunder_result *contains = sunder_contains_state(ctx, L(DATA_KEY));
        int exists;
        int ok = sunder_get_bool(sunder_result_value(contains), &exists) && exists;
        sunder_free(contains);
        sunder_result *read = sunder_get(ctx, SUNDER_STATE, L(DATA_KEY));
        sunder_text value;
        ok = ok && sunder_get_text(sunder_result_value(read), &value) && equal(value, L(DATA_VALUE));
        sunder_free(read);
        return ok && consume(sunder_delete(ctx, SUNDER_STATE, L(DATA_KEY)));
    }
    case SUNDER_SHUTDOWN:
        return (equal(call->reason, L(SHUTDOWN_REASON)) || equal(call->reason, L("lifecycle-faulted"))) &&
               consume(sunder_log(ctx, SUNDER_DEBUG, L("retired"), L("stopped"), NULL));
    case SUNDER_CALLBACK_START:
    case SUNDER_AUTH_CONNECT: {
        sunder_text purpose;
        if (sunder_get_text(sunder_member(call->request, L("purpose")), &purpose) && equal(purpose, L("pause"))) {
            return sunder_propagate(reply, sunder_contains_state(ctx, L("paused")));
        }
        sunder_text session;
        if (!sunder_get_text(sunder_member(call->request, call->operation == SUNDER_CALLBACK_START
            ? L("callbackSessionId") : L("authSessionId")), &session)) return 0;
        const sunder_field fields[] = {
            {L("packageId"), SUNDER_STRING, L(PACKAGE_ID), 0, 0},
            {L("callbackSessionId"), SUNDER_STRING, session, 0, 0},
            {L("flow"), SUNDER_STRING, L("browser"), 0, 0},
            {L("launchUrl"), SUNDER_STRING, L("https://provider.invalid/sign-in"), 0, 0},
            {L("message"), SUNDER_STRING, L("Ready"), 0, 0},
        };
        return sunder_propagate(reply, sunder_object(fields, 5));
    }
    case SUNDER_CALLBACK_COMPLETE: {
        sunder_text session;
        if (!sunder_get_text(sunder_member(call->request, L("callbackSessionId")), &session)) return 0;
        const sunder_field fields[] = {
            {L("packageId"), SUNDER_STRING, L(PACKAGE_ID), 0, 0},
            {L("callbackSessionId"), SUNDER_STRING, session, 0, 0},
            {L("state"), SUNDER_STRING, L("completed"), 0, 0},
            {L("message"), SUNDER_STRING, L("Ready"), 0, 0},
        };
        return sunder_propagate(reply, sunder_object(fields, 4));
    }
    case SUNDER_CALLBACK_CANCEL:
        return 1;
    case SUNDER_AUTH_STATUS:
    case SUNDER_AUTH_DISCONNECT:
    case SUNDER_AUTH_COMPLETE: {
        const sunder_field fields[] = {
            {L("packageId"), SUNDER_STRING, L(PACKAGE_ID), 0, 0},
            {L("status"), SUNDER_STRING, L("not-connected"), 0, 0},
            {L("message"), SUNDER_STRING, L("Ready"), 0, 0},
            {L("canAuthorize"), SUNDER_BOOL, L(""), 1, 0},
            {L("canDisconnect"), SUNDER_BOOL, L(""), 0, 0},
        };
        return sunder_propagate(reply, sunder_object(fields, 5));
    }
    default:
        return 0;
    }
}

static int files(const sunder_context *ctx) {
    char large[2 * 32769];
    for (size_t i = 0; i < sizeof(large); i += 2) memcpy(large + i, "\xC3\xA9", 2);
    const sunder_text expected = sunder_string(large, sizeof(large));
    if (!consume(sunder_set(ctx, SUNDER_SECRETS, L("large"), expected))) return 0;
    sunder_result *secret = sunder_get(ctx, SUNDER_SECRETS, L("large"));
    sunder_text value;
    int ok = sunder_get_text(sunder_result_value(secret), &value) && equal(value, expected);
    sunder_free(secret);
    if (!ok || !consume(sunder_delete(ctx, SUNDER_SECRETS, L("large")))) return 0;
    sunder_result *stored = sunder_stored_setting(ctx, L("enabled"));
    ok = sunder_kind(sunder_result_value(stored)) == SUNDER_NULL;
    sunder_free(stored);
    if (!ok) return 0;
    sunder_result *setting = sunder_get(ctx, SUNDER_SETTINGS, L("enabled"));
    ok = sunder_get_text(sunder_result_value(setting), &value) && equal(value, L("true"));
    sunder_free(setting);
    if (!ok || !consume(sunder_set(ctx, SUNDER_SETTINGS, L("enabled"), L("false"))) ||
        !consume(sunder_delete(ctx, SUNDER_SETTINGS, L("enabled")))) return 0;
    const unsigned char data[] = {255, 0, 1};
    const sunder_bytes bytes = {data, sizeof(data)};
    if (!consume(sunder_write_file(ctx, L("folder/data"), bytes))) return 0;
    sunder_result *file = sunder_read_file(ctx, L("folder/data"));
    sunder_bytes actual = sunder_result_bytes(file);
    ok = sunder_ok(file) && actual.size == bytes.size && !memcmp(actual.data, data, bytes.size);
    sunder_free(file);
    return ok && consume(sunder_delete_file(ctx, L("folder/data")));
}

static int domain(const sunder_context *ctx, sunder_reply *reply) {
    sunder_result *details = sunder_parse(ctx, L(DOMAIN_DETAILS));
    int ok = sunder_domain(reply, L(DOMAIN_CODE), L(DOMAIN_MESSAGE), sunder_result_value(details));
    sunder_free(details);
    return ok;
}

static int check_values(void) {
    if (!check_linkage() || sunder_kind(NULL) != SUNDER_MISSING || sunder_scalar_count(L("\xFF")) != SIZE_MAX ||
        sunder_scalar_count(L("\xF0\x9F\x8C\xBB\0")) != 2 || !sunder_cancelled(NULL)) return 0;
    const sunder_field fields[] = {
        {L("text"), SUNDER_STRING, L("\xC3\xA9\0b"), 0, 0},
        {L("count"), SUNDER_INTEGER, L(""), -9007199254740991LL, 0},
        {L("ratio"), SUNDER_NUMBER, L(""), 0, 1.25},
        {L("TEXT"), SUNDER_NULL, L(""), 0, 0},
    };
    if (consume(sunder_object(fields, 4)) || consume(sunder_object(NULL, 1))) return 0;
    sunder_result *object = sunder_object(fields, 3);
    const sunder_value *data = sunder_result_value(object);
    sunder_text s;
    int64_t n;
    double ratio;
    sunder_host_error host;
    int ok = !sunder_result_host_error(object, &host) && !sunder_result_cancelled(object) &&
        sunder_kind(data) == SUNDER_OBJECT && sunder_count(data) == 3 &&
        !sunder_get_text(sunder_member(data, L("text")), NULL) &&
        sunder_get_text(sunder_member(data, L("text")), &s) && equal(s, fields[0].text) &&
        sunder_get_integer(sunder_member(data, L("count")), &n) && n == fields[1].integer &&
        sunder_get_number(sunder_member(data, L("ratio")), &ratio) && ratio == fields[2].number &&
        !sunder_get_integer(sunder_member(data, L("ratio")), &n);
    sunder_free(object);
    return ok;
}
#endif
