// SPDX-License-Identifier: AGPL-3.0-only
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Targemly.App.Services;

internal static class NanoAssets
{
    internal const string BaselineSha256 = "E12058621C3BF274A6EB7C9A67B9CAE8A7F33C9C1122BE3ED9FC6FA6EB2334A0";
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "nano");
    public static string Model => Path.Combine(Folder, "model.gguf");
    public static string Executable => Path.Combine(Folder, "runtime", "llama-server.exe");
    public static bool IsInstalled => File.Exists(Model) && File.Exists(Executable);
    public static string DefaultModel => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads", "Targemly-Nano-Export-Test", "Nano-Models", "Targemly-Nano-V1-epoch-02-Q4_K_M.gguf");
    public static string DefaultExecutable => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Targemly-Nano-Lab", "runtime-vulkan", "llama-server.exe");

    public static string Device()
    {
        try
        {
            var file = Path.Combine(Folder, "device.txt");
            if (File.Exists(file))
            {
                var value = File.ReadAllText(file).Trim();
                if (Regex.IsMatch(value, @"^Vulkan[0-9]+$")) return value;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return "Vulkan0";
    }

    public static void Install(string sourceModel, string sourceExe)
    {
        if (IsInstalled) throw new InvalidOperationException("Nano is already installed.");
        if (!string.Equals(Path.GetFileName(sourceExe), "llama-server.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(sourceExe))
            throw new InvalidDataException("Select the previously tested Vulkan llama-server.exe.");
        var stage = Folder + ".install-" + Guid.NewGuid().ToString("N");
        string? backup = null;
        try
        {
            Directory.CreateDirectory(stage);
            var copiedModel = Path.Combine(stage, "model.gguf");
            File.Copy(sourceModel, copiedModel);
            using (var stream = File.OpenRead(copiedModel))
                if (Convert.ToHexString(SHA256.HashData(stream)) != BaselineSha256)
                    throw new InvalidDataException("Nano V1 Epoch 2 Q4_K_M SHA256 mismatch.");
            var runtime = Path.Combine(stage, "runtime");
            Directory.CreateDirectory(runtime);
            // Copy only the trusted, flat Vulkan runtime's executable, DLLs and notices.
            foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(Path.GetFullPath(sourceExe))!))
            {
                var name = Path.GetFileName(file);
                if (string.Equals(name, "llama-server.exe", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetExtension(file), ".dll", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("NOTICE", StringComparison.OrdinalIgnoreCase))
                    File.Copy(file, Path.Combine(runtime, name));
            }
            if (!File.Exists(Path.Combine(runtime, "llama-server.exe"))) throw new IOException("Runtime copy failed.");
            File.WriteAllText(Path.Combine(stage, "device.txt"), Device());
            if (Directory.Exists(Folder))
            {
                backup = Folder + ".previous-" + Guid.NewGuid().ToString("N");
                Directory.Move(Folder, backup);
            }
            Directory.Move(stage, Folder);
        }
        catch
        {
            if (backup is not null && Directory.Exists(backup) && !Directory.Exists(Folder)) Directory.Move(backup, Folder);
            throw;
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                try { Directory.Delete(stage, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
