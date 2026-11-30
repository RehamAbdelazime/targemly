// SPDX-License-Identifier: AGPL-3.0-only
namespace Targemly.Core;

/// <summary>Immutable display transaction. A monotonically increasing version
/// also lets a delayed UI callback reject a superseded show or clear.</summary>
public sealed record LiveSubtitleDisplay(long Version, string? Text, TextBox? Box, int DurationMs);

/// <summary>
/// Single owner of the confirmed live source and its displayed result.
/// All calls are serialized by the pipeline gate. A returning caption always
/// obtains a new request identity; an old request can never regain ownership.
/// </summary>
internal sealed class LiveSubtitleLifecycle
{
    internal sealed record Published(SubtitleRequest Request, string Translation, LineOrigin Origin);

    private long displayVersion;
    public SubtitleRequest? Current { get; private set; }
    public Published? Displayed { get; private set; }
    private Published? immediatelyRetired;

    public bool Owns(SubtitleRequest request) => ReferenceEquals(Current, request) && !request.Superseded;
    public bool CanPublish(SubtitleRequest request) => Owns(request) &&
        (Displayed is null || !ReferenceEquals(Displayed.Request, request));
    public bool IsCurrentDisplay(long version) => version == displayVersion;

    public Published? RecallImmediatelyRetired(string source) =>
        immediatelyRetired is { } old && old.Request.Source == source ? old : null;

    public void Confirm(SubtitleRequest request)
    {
        if (Current is not null) throw new InvalidOperationException("Retire the previous live source first.");
        Current = request;
        immediatelyRetired = null;
    }

    public LiveSubtitleDisplay Publish(SubtitleRequest request, string translation, LineOrigin origin, int durationMs)
    {
        if (!Owns(request)) throw new InvalidOperationException("Non-current live source cannot publish.");
        Displayed = new(request, translation, origin);
        return new(++displayVersion, translation, request.Box, durationMs);
    }

    public LiveSubtitleDisplay? Retire(long now, bool preserveCompletedPrefix = false)
    {
        if (Current is not { } previous) return null;
        previous.LeftAt ??= now;
        previous.Superseded = true;
        immediatelyRetired = Displayed is { } shown && ReferenceEquals(shown.Request, previous) ? shown : null;
        Current = null;
        // The caller has proved that the already displayed complete text
        // remains a literal prefix of the newly confirmed source. Its result
        // stays visible until the new owner publishes or is retired.
        if (preserveCompletedPrefix && Displayed is not null) return null;
        Displayed = null;
        return new(++displayVersion, null, null, 0);
    }

    public LiveSubtitleDisplay Reset(long now)
    {
        Retire(now);
        immediatelyRetired = null;
        return new(++displayVersion, null, null, 0);
    }
}
