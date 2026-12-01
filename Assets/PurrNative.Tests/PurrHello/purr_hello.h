#pragma once
#include "purrnative.h"

// Every PN_API function is callable from C#: purr_hello_add -> PurrHello.Add.
// Save the .cpp and the editor rebuilds and swaps it in (about a second), even in play mode.
PN_API int32_t purr_hello_add(int32_t a, int32_t b);
