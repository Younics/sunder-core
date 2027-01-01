// The adapter reads static, zero-terminated UTF-8 strings from this module's memory.
const char *heading(void) { return "Worker reply"; }
const char *placeholder(void) { return "Sunder App"; }
const char *action(int busy) { return busy ? "Sending…" : "Say hello"; }
