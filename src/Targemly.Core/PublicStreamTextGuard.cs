// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>
/// Preserves translations verbatim at every storage and output boundary.
/// Translation/tone policy belongs to the external model prompt; altering Arabic
/// tokens here broke meaning, speaker agreement and historical data integrity.
/// This compatibility API intentionally performs no lexical substitution.
/// </summary>
public static class PublicStreamTextGuard
{
    public static string Sanitize(string? text) => text ?? string.Empty;
}
