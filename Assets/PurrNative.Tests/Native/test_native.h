// Test library for PurrNative. Everything marked PN_API / PN_STRUCT gets C# bindings generated
// into ../Runtime/TestNative.g.cs. Keep the boundary plain C: fixed-width ints, floats, POD structs
// and pointers to them.
#pragma once
#include "purrnative.h"

PN_STRUCT typedef struct tn_vec3 {
    float x;
    float y;
    float z;
} tn_vec3;

PN_STRUCT typedef struct tn_stats {
    float min, max, mean;
    int32_t count;
} tn_stats;

// Bumped by hand while testing hot reload; the sample shows it live.
PN_API int32_t tn_version(void);

PN_API int32_t tn_add(int32_t a, int32_t b);
PN_API float tn_sum(const float* values, int32_t count);
PN_API bool tn_is_positive(float value);
PN_API tn_vec3 tn_cross(tn_vec3 a, tn_vec3 b);
PN_API void tn_scale(tn_vec3* v, float s);

// Uses std::sort and std::vector, to prove the C++ runtime links on every target.
PN_API void tn_sort(float* values, int32_t count);
PN_API tn_stats tn_compute_stats(const float* values, int32_t count);

// Implemented in plain C (hash.c), to prove mixed C/C++ sources build everywhere.
PN_API uint64_t tn_fnv1a(const uint8_t* data, size_t length);
