// SPDX-License-Identifier: AGPL-3.0-only
using Targemly.Core;

namespace Targemly.Translation;

/// <summary>Legacy API compatibility: never mutate a model translation by static replacement.</summary>
public static class StreamSafeArabic
{
    public static string Soften(string text) => PublicStreamTextGuard.Sanitize(text);
}
