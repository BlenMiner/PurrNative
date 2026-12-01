// purrnative.h: #include "purrnative.h" from your library's headers. It is on the include path of
// every PurrNative build (Zig adds this folder; IL2CPP copies all native files into one folder).
//
//   PN_API     in front of a function declaration: C# bindings are generated for it.
//   PN_STRUCT  in front of a struct: it is mirrored in C# with the same memory layout.
//
// What can cross into C#: fixed-width ints (int32_t, uint64_t, ...), float, double, bool, size_t,
// PN_STRUCT structs, and pointers to any of those.
#pragma once
#include <stdint.h>
#include <stddef.h>
#include <stdbool.h>

#ifdef __cplusplus
#define PN_EXTERN_C extern "C"
#else
#define PN_EXTERN_C
#endif

#if defined(_WIN32)
#define PN_API PN_EXTERN_C __declspec(dllexport)
#else
#define PN_API PN_EXTERN_C __attribute__((visibility("default")))
#endif

#define PN_STRUCT
