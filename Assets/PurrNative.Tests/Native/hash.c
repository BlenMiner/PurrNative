#include "test_native.h"

uint64_t tn_fnv1a(const uint8_t* data, size_t length)
{
    uint64_t hash = 14695981039346656037ull;
    for (size_t i = 0; i < length; i++) {
        hash ^= data[i];
        hash *= 1099511628211ull;
    }
    return hash;
}
