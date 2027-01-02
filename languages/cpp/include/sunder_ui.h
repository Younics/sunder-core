#ifndef SUNDER_UI_H
#define SUNDER_UI_H

/* Freestanding C17. This header has no dependency on the native Worker library.
   The generated Wasm adapter owns linear memory and the async completion. */
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define SUNDER_UI_ABI_VERSION 1
typedef struct { const char *data; size_t size; } sunder_ui_text;
static inline sunder_ui_text sunder_ui_string(const char *data, size_t size) {
    sunder_ui_text text = {data, size};
    return text;
}
#define SUNDER_UI_LITERAL(s) sunder_ui_string("" s, sizeof(s) - 1)

typedef uint32_t sunder_ui_call;
typedef enum {
    SUNDER_UI_OK, SUNDER_UI_UNAVAILABLE, SUNDER_UI_CANCELLED, SUNDER_UI_INVALID_RESPONSE
} sunder_ui_status;
typedef enum {
    SUNDER_UI_HEADING, SUNDER_UI_PLACEHOLDER, SUNDER_UI_ACTION, SUNDER_UI_PENDING
} sunder_ui_label;
typedef enum {
    SUNDER_UI_STRING, SUNDER_UI_BOOL, SUNDER_UI_INTEGER, SUNDER_UI_NUMBER
} sunder_ui_kind;
typedef struct {
    sunder_ui_kind kind;
    sunder_ui_text text;
    double number;
} sunder_ui_value;

/* The generated method passes fields in declaration order. All field data is
   borrowed for the synchronous submit. Return 1 to accept, 0 to reject. An
   accepted call has one completion, including cancellation during disposal. */
typedef struct {
    sunder_ui_call call;
    int (*send)(sunder_ui_call, uint32_t method, const sunder_ui_value *fields, size_t count);
} sunder_ui_client;
static inline int sunder_ui_submit(sunder_ui_client client, uint32_t method,
                                   const sunder_ui_value *fields, size_t count) {
    return client.call && client.send && (!count || fields) &&
           client.send(client.call, method, fields, count) == 1;
}

#ifdef __cplusplus
}
#endif
#endif
