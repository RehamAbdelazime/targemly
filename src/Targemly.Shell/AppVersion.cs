// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;

namespace Targemly.Shell;

public static class AppVersion
{
    public static string Current(Assembly assembly) =>
        (assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];
}
