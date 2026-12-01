#include "test_native.h"

#include <algorithm>
#include <vector>

int32_t tn_version(void) { return 1; }

int32_t tn_add(int32_t a, int32_t b) { return a + b; }

float tn_sum(const float* values, int32_t count)
{
    float total = 0.0f;
    for (int32_t i = 0; i < count; i++) total += values[i];
    return total;
}

bool tn_is_positive(float value) { return value > 0.0f; }

tn_vec3 tn_cross(tn_vec3 a, tn_vec3 b)
{
    return tn_vec3{ a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x };
}

void tn_scale(tn_vec3* v, float s)
{
    v->x *= s;
    v->y *= s;
    v->z *= s;
}

void tn_sort(float* values, int32_t count) { std::sort(values, values + count); }

tn_stats tn_compute_stats(const float* values, int32_t count)
{
    tn_stats stats{ 0, 0, 0, count };
    if (count <= 0) return stats;

    std::vector<float> copy(values, values + count);
    auto [lo, hi] = std::minmax_element(copy.begin(), copy.end());
    stats.min = *lo;
    stats.max = *hi;
    stats.mean = tn_sum(values, count) / (float)count;
    return stats;
}
