// SPDX-License-Identifier: AGPL-3.0-only
using Targemly.Core;

namespace Targemly.Shell;

public sealed partial class AppController
{
    public IReadOnlyList<LiveZoneSettings> ConfiguredLiveZones =>
        (settings.LiveZones ?? LiveZoneSettings.Defaults()).AsReadOnly();

    public void UpdateLiveZone(LiveZoneSettings config)
    {
        if (config.Slot is < 2 or > 4) return;
        var zones = (settings.LiveZones ?? LiveZoneSettings.Defaults()).ToList();
        zones.RemoveAll(item => item.Slot == config.Slot);
        zones.Add(LiveZoneSettings.Safe(config));
        Settings = settings with { LiveZones = zones.OrderBy(item => item.Slot).ToList() };
    }

    public void TestLiveZone(int slot)
    {
        if (lastFrame is { } frame) liveZones?.RequestNow(slot, frame);
    }

    private void SyncZoneStyles()
    {
        foreach (var slot in new[] { 2, 3, 4 })
            server.SendZoneStyle(slot, ConfiguredLiveZones.FirstOrDefault(x => x.Slot == slot)?.Appearance);
    }

    private void RebuildLiveZones()
    {
        SyncZoneStyles();
        liveZones?.Dispose();
        liveZones = null;
        var configured = settings.LiveZones ?? LiveZoneSettings.Defaults();
        if (!configured.Any(item => item.Enabled)) return;
        // A separate cheap reader prevents concurrency between subtitle OCR and
        // additional UI text OCR. Extra OCR itself is serialized by the coordinator.
        var regionReader = services.MakeReader(settings.SourceLanguage);
        if (regionReader is null) return;
        LiveZoneCoordinator? built = null;
        built = new LiveZoneCoordinator(configured, regionReader, () => MakeTranslator(InferenceWorkKind.LiveZone), server,
            (slot, source, target) => post(() =>
            {
                if (ReferenceEquals(liveZones, built)) LiveZoneTranslated?.Invoke(slot, source, target);
            }),
            (slot, message) => post(() =>
            {
                if (ReferenceEquals(liveZones, built)) LiveZoneStatusChanged?.Invoke(slot, message);
            }));
        liveZones = built;
    }
}
