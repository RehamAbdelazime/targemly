// SPDX-License-Identifier: AGPL-3.0-only
using Windows.Devices.Enumeration;

namespace Targemly.App.Services;

/// <summary>Windows video input devices (UVC capture cards and webcams). Not desktop windows.</summary>
internal static class VideoCaptureDeviceCatalog
{
    internal sealed record Device(string Id, string Name);

    public static async Task<IReadOnlyList<Device>> FindAsync()
    {
        // Uses Windows camera discovery, not a title search. The Id is stable across picker refreshes.
        var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
        return devices.Where(item => item.IsEnabled)
            .Select(item => new Device(item.Id, item.Name))
            .OrderByDescending(item => LooksLikeCaptureCard(item.Name))
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool LooksLikeCaptureCard(string name) =>
        new[] { "capture", "elgato", "avermedia", "usb video", "cam link", "hdmi", "ezcap" }
            .Any(term => name.Contains(term, StringComparison.OrdinalIgnoreCase));
}
