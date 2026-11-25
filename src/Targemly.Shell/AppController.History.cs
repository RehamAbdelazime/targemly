// SPDX-License-Identifier: AGPL-3.0-only

using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Targemly.Core;



using Targemly.Translation;

namespace Targemly.Shell;

public sealed partial class AppController
{
    /// <summary>Gösterilen satır geçmişe eklenir (arayüz iş parçacığında) ve dosyaya yazılır.</summary>
    private void AddToHistory(string source, string translation, LineOrigin origin)
    {
        // Archive the full, raw accepted subtitle first. UI history remains bounded
        // for responsiveness, but is never treated as the permanent data store.
        try { archive?.Append(source, translation, origin); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            SubtitleLog.Write($"archive write failed ({error.GetType().Name}); history.json fallback retained");
        }
        if (!history.Add(source, translation, origin)) return;
        Changed(nameof(History));
        SaveHistory();
    }

    /// <summary>Geçmişi siler (dosyadaki de boşalır).</summary>
    public void ClearHistory()
    {
        history.Clear();
        Changed(nameof(History));
        SaveHistory();
    }

    /// <summary>Bekleyen geçmiş yazmalarının bitmesini bekler (testler ve kapanış için).</summary>
    public Task WaitForHistoryAsync() => historySave;

    private void SaveHistory()
    {
        if (services.HistoryFile is not { } file) return;
        var copy = history.Copy();
        historySave = historySave.ContinueWith(_ =>
        {
            try { copy.Save(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }
}
