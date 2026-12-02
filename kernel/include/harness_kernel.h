#ifndef HARNESS_KERNEL_H
#define HARNESS_KERNEL_H
#include <stddef.h>
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
/* All spans are borrowed for this call. Set output to NULL for the UTF-8
   byte count. No bytes are written if capacity is too small. No trailing NUL.
   -1 invalid profile, -2 missing selection, -3 incompatible provider. */
int32_t hp_resolve_v1(const uint8_t *profile, size_t profile_len,
                      const uint8_t *platform, size_t platform_len,
                      const uint8_t *service, size_t service_len, uint32_t abi,
                      uint8_t *output, size_t capacity);
/* All manifest entries as a UTF-8 JSON array, with enabled evaluated for this
   platform. Uses the same two-call buffer contract as hp_resolve_v1. */
int32_t hp_plugin_catalog_v1(const uint8_t *profile, size_t profile_len,
                             const uint8_t *platform, size_t platform_len,
                             uint8_t *output, size_t capacity);
/* Desktop native UI providers export this symbol. Called once on the main
   thread. The provider owns its event loop and returns a process exit code. */
typedef int32_t (*hp_ui_run_fn_v1)(void);
#ifdef __cplusplus
}
#endif
#endif
