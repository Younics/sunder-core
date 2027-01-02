#ifndef SUNDER_H
#define SUNDER_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define SUNDER_ABI_VERSION 1

/* All text is length-delimited UTF-8. Embedded zeroes are valid. Input spans
   are borrowed until the function returns. A null pointer requires size zero. */
typedef struct { const char *data; size_t size; } sunder_text;
typedef struct { const unsigned char *data; size_t size; } sunder_bytes;
static inline sunder_text sunder_string(const char *data, size_t size) {
    sunder_text text = {data, size};
    return text;
}
#define SUNDER_LITERAL(s) sunder_string("" s, sizeof(s) - 1)

typedef struct sunder_context sunder_context;
typedef struct sunder_rpc sunder_rpc;
typedef struct sunder_value sunder_value;
typedef struct sunder_reply sunder_reply;
typedef struct sunder_result sunder_result;

enum {
    SUNDER_INVOKE = 1, SUNDER_STREAM,
    SUNDER_CANDIDATE = 10, SUNDER_COMMIT, SUNDER_PREPARE_MIGRATIONS, SUNDER_ACTIVATE, SUNDER_SHUTDOWN,
    SUNDER_CALLBACK_START = 20, SUNDER_CALLBACK_COMPLETE, SUNDER_CALLBACK_CANCEL,
    SUNDER_AUTH_STATUS, SUNDER_AUTH_CONNECT, SUNDER_AUTH_COMPLETE, SUNDER_AUTH_DISCONNECT,
    SUNDER_MIGRATION = 30
};

/* These pointers and all derived views expire when the handler returns.
   The dynamic migration resolver receives only store and key. For shutdown,
   reason contains the Host's retirement reason. Other unused fields are empty. */
typedef struct {
    uint32_t operation;
    const sunder_context *context;
    const sunder_rpc *rpc;
    sunder_text provider, service, method;
    const sunder_value *request;
    const sunder_value *metadata;
    sunder_text reason, store, key;
} sunder_call;

/* Calls can overlap. Do not retain pointers, cross the ABI with an exception,
   or write to stdout. Return 1 on success. A zero return hides private errors.
   Invoke once from main and exit immediately with the returned process code. */
typedef int (*sunder_handler)(const sunder_call *, sunder_reply *);
int sunder_run_v1(sunder_text registration, sunder_handler handler);

enum {
    SUNDER_MISSING, SUNDER_NULL, SUNDER_BOOL, SUNDER_INTEGER, SUNDER_NUMBER,
    SUNDER_STRING, SUNDER_ARRAY, SUNDER_OBJECT
};
int sunder_kind(const sunder_value *value);
size_t sunder_count(const sunder_value *value);
const sunder_value *sunder_member(const sunder_value *object, sunder_text key);
const sunder_value *sunder_item(const sunder_value *array, size_t index);
int sunder_get_text(const sunder_value *value, sunder_text *out);
int sunder_get_bool(const sunder_value *value, int *out);
int sunder_get_integer(const sunder_value *value, int64_t *out);
int sunder_get_number(const sunder_value *value, double *out);
/* Returns SIZE_MAX for invalid UTF-8. */
size_t sunder_scalar_count(sunder_text text);

/* Appended text becomes one JSON string. Alternatively, set a complete value
   once. An empty successful handler returns JSON null. A domain error must
   have been declared on this method; details may be NULL. */
int sunder_write(sunder_reply *reply, sunder_text text);
int sunder_write_value(sunder_reply *reply, const sunder_value *value);
int sunder_write_bool(sunder_reply *reply, int value);
int sunder_write_integer(sunder_reply *reply, int64_t value);
int sunder_write_number(sunder_reply *reply, double value);
/* Borrow for validation until the next write or the end of the handler. */
const sunder_value *sunder_reply_value(const sunder_reply *reply);
int sunder_domain(sunder_reply *reply, sunder_text code, sunder_text message, const sunder_value *details);
int sunder_emit(const sunder_context *context, const sunder_value *value);
int sunder_cancelled(const sunder_context *context);
int sunder_report_generation_fault(const sunder_context *context, sunder_text code);

/* A result owns its value and all borrowed views. Free it exactly once.
   Null is an allocation or boundary failure. sunder_propagate consumes its
   result, preserving authenticated Host failure classification. */
void sunder_free(sunder_result *result);
int sunder_ok(const sunder_result *result);
const sunder_value *sunder_result_value(const sunder_result *result);
/* Returns an empty span for a missing file. Check sunder_kind() for null. */
sunder_bytes sunder_result_bytes(const sunder_result *result);
sunder_text sunder_error_code(const sunder_result *result);
int sunder_result_cancelled(const sunder_result *result);
/* Available only for an authenticated Host error. All returned spans and the
   optional details value expire when result is freed or propagated. Dispatch
   and retry apply only to this operation, never to the enclosing handler. */
typedef struct {
    sunder_text kind, code, message;
    const sunder_value *details;
    int possibly_dispatched, retry_safe;
} sunder_host_error;
int sunder_result_host_error(const sunder_result *result, sunder_host_error *out);
int sunder_propagate(sunder_reply *reply, sunder_result *result);

/* Construct immutable values for typed clients, events and custom replies.
   Initialize the entire struct, zeroing unused fields. Booleans use integer 0 or 1. */
typedef struct {
    sunder_text name;
    uint32_t kind;
    sunder_text text;
    int64_t integer;
    double number;
} sunder_field;
sunder_result *sunder_object(const sunder_field *fields, size_t count);
sunder_result *sunder_parse(const sunder_context *context, sunder_text json);
sunder_result *sunder_serialize(const sunder_value *value);

enum { SUNDER_STATE = 1, SUNDER_SETTINGS, SUNDER_SECRETS };
enum { SUNDER_TRACE, SUNDER_DEBUG, SUNDER_INFORMATION, SUNDER_WARNING, SUNDER_ERROR, SUNDER_CRITICAL };
/* A missing value is JSON null. State and settings operations never accept
   absolute file paths. Provide a zero-length prefix for all state keys. */
sunder_result *sunder_get(const sunder_context *context, int store, sunder_text key);
sunder_result *sunder_stored_setting(const sunder_context *context, sunder_text key);
sunder_result *sunder_set(const sunder_context *context, int store, sunder_text key, sunder_text value);
sunder_result *sunder_delete(const sunder_context *context, int store, sunder_text key);
sunder_result *sunder_contains_state(const sunder_context *context, sunder_text key);
sunder_result *sunder_state_keys(const sunder_context *context, sunder_text prefix);
sunder_result *sunder_read_file(const sunder_context *context, sunder_text path);
sunder_result *sunder_write_file(const sunder_context *context, sunder_text path, sunder_bytes contents);
sunder_result *sunder_delete_file(const sunder_context *context, sunder_text path);
sunder_result *sunder_log(const sunder_context *context, int level, sunder_text event_name,
                          sunder_text message, const sunder_value *attributes);
/* Snapshot: packageId, packageVersion, activationId, generation (nullable),
   contentRoot, temporaryRoot, workspace (nullable), limits. */
sunder_result *sunder_environment(const sunder_context *context);

/* The callback and state are borrowed for this synchronous operation only.
   Return zero to stop observation. Streams drain before the function returns. */
typedef int (*sunder_observer)(void *state, const sunder_value *event);
typedef int (*sunder_scope_action)(void *state, const sunder_rpc *rpc, sunder_reply *reply);
typedef int (*sunder_content_reader)(void *state, sunder_bytes chunk);
sunder_result *sunder_scope(const sunder_context *context, sunder_text deadline_utc, int receiver_owned,
                            sunder_scope_action action, void *state);
sunder_result *sunder_discover(const sunder_rpc *rpc, sunder_text contract);
sunder_result *sunder_provider(const sunder_rpc *rpc, sunder_text endpoint);
sunder_result *sunder_report_invariant(const sunder_rpc *rpc, sunder_text endpoint);
sunder_result *sunder_watch(const sunder_rpc *rpc, uint64_t revision, uint64_t sequence,
                            sunder_observer observer, void *state);
sunder_result *sunder_invoke(const sunder_rpc *rpc, sunder_text endpoint, sunder_text service,
                             sunder_text method, const sunder_value *request);
sunder_result *sunder_subscribe(const sunder_rpc *rpc, sunder_text endpoint, sunder_text service,
                                sunder_text method, const sunder_value *request, sunder_observer observer, void *state);
typedef struct {
    sunder_text media_type, file_name, expires_at_utc;
    uint8_t maximum_uses;
} sunder_content_options;
sunder_result *sunder_register_content(const sunder_rpc *rpc, sunder_text file_path, sunder_text endpoint,
                                      sunder_content_options options);
sunder_result *sunder_read_content(const sunder_rpc *rpc, const sunder_value *reference,
                                  sunder_content_reader reader, void *state);

#ifdef __cplusplus
}
#endif
#endif
