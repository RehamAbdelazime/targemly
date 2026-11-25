// SPDX-License-Identifier: AGPL-3.0-only
using Targemly.Core;
namespace Targemly.Shell;

/// <summary>The state of a Windows capture source, independent of any console or TV.</summary>
public enum SessionPhase { Connecting, Streaming, Disconnected }
public enum DisconnectKind { Stopped, Network, NotFound, Other }
public sealed record DisconnectReason(DisconnectKind Kind, string? Detail = null);
public sealed record SessionState(SessionPhase Phase, DisconnectReason? Reason = null)
{
    public static readonly SessionState Connecting = new(SessionPhase.Connecting);
    public static readonly SessionState Streaming = new(SessionPhase.Streaming);
    public static SessionState Disconnected(DisconnectKind kind, string? detail = null) =>
        new(SessionPhase.Disconnected, new DisconnectReason(kind, detail));
}
/// <summary>Receives video frames from the selected OBS/window/monitor capture source.</summary>
public interface IStreamSession : IDisposable
{
    event Action<Frame>? FrameReceived;
    event Action<SessionState>? StateChanged;
    void Start();
    void Stop();
    void ReconnectNow();
}
