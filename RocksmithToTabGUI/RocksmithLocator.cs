/// Taken and adapted from RSTabExplorer: https://github.com/andulv/RSTabExplorer
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace RocksmithToTabGUI
{
    public static class RocksmithLocator
    {
        [SupportedOSPlatform("windows")]
        public static string SteamFolder()
        {
            RegistryKey steamKey = Registry.LocalMachine.OpenSubKey(@"Software\Valve\Steam")
                ?? Registry.LocalMachine.OpenSubKey(@"Software\Wow6432Node\Valve\Steam")
                ?? Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            return steamKey?.GetValue("InstallPath")?.ToString()
                ?? steamKey?.GetValue("SteamPath")?.ToString();
        }

        [SupportedOSPlatform("windows")]
        public static List<string> SteamLibraryFolders()
        {
            var folders = new List<string>();
            try
            {
                string steamFolder = SteamFolder();
                if (!string.IsNullOrWhiteSpace(steamFolder))
                {
                    folders.Add(steamFolder);
                    AddLibrariesFromVdf(Path.Combine(steamFolder, "steamapps", "libraryfolders.vdf"), folders);
                    AddLibrariesFromVdf(Path.Combine(steamFolder, "config", "libraryfolders.vdf"), folders);
                    AddLibrariesFromVdf(Path.Combine(steamFolder, "config", "config.vdf"), folders);
                }
            }
            catch
            {
                // Ignore Steam lookup errors
            }

            return folders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static void AddLibrariesFromVdf(string vdfPath, List<string> folders)
        {
            if (!File.Exists(vdfPath))
                return;

            // Matches both modern Steam libraryfolders.vdf ("path" "D:\\SteamLibrary")
            // and legacy config.vdf ("BaseInstallFolder_1" "D:\\SteamLibrary")
            var pathRegex = new Regex("\"(?:path|BaseInstallFolder[^\"]*)\"\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
            foreach (var line in File.ReadLines(vdfPath))
            {
                var match = pathRegex.Match(line);
                if (match.Success)
                {
                    string unescaped = match.Groups[1].Value.Replace(@"\\", @"\");
                    if (Directory.Exists(unescaped))
                        folders.Add(unescaped);
                }
            }
        }

        [SupportedOSPlatform("windows")]
        public static string Rocksmith2014FolderFromUbisoftKey()
        {
            RegistryKey ubiKey = Registry.LocalMachine.OpenSubKey(@"Software\Ubisoft\Rocksmith2014")
                ?? Registry.LocalMachine.OpenSubKey(@"Software\Wow6432Node\Ubisoft\Rocksmith2014");
            return ubiKey?.GetValue("installdir")?.ToString();
        }

        public static string Rocksmith2014Folder()
        {
            if (OperatingSystem.IsWindows())
            {
                foreach (var lib in SteamLibraryFolders())
                {
                    string candidate = Path.Combine(lib, "steamapps", "common", "Rocksmith2014");
                    if (Directory.Exists(candidate))
                        return candidate;
                }

                try
                {
                    return Rocksmith2014FolderFromUbisoftKey();
                }
                catch
                {
                    return null;
                }
            }

            string homeDir = Environment.GetEnvironmentVariable("HOME") ?? string.Empty;
            var unixRoots = new List<string>();
            if (OperatingSystem.IsMacOS())
            {
                unixRoots.Add(Path.Combine(homeDir, "Library", "Application Support", "Steam"));
            }
            else if (OperatingSystem.IsLinux())
            {
                unixRoots.Add(Path.Combine(homeDir, ".local", "share", "Steam"));
                unixRoots.Add(Path.Combine(homeDir, ".steam", "steam"));
                unixRoots.Add(Path.Combine(homeDir, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"));
            }

            var libraries = new List<string>();
            foreach (var root in unixRoots)
            {
                if (!Directory.Exists(root))
                    continue;
                libraries.Add(root);
                AddLibrariesFromVdf(Path.Combine(root, "steamapps", "libraryfolders.vdf"), libraries);
                AddLibrariesFromVdf(Path.Combine(root, "config", "libraryfolders.vdf"), libraries);
            }

            foreach (var lib in libraries.Distinct())
            {
                string candidate = Path.Combine(lib, "steamapps", "common", "Rocksmith2014");
                if (Directory.Exists(candidate))
                    return candidate;
                string alt = Path.Combine(lib, "SteamApps", "common", "Rocksmith2014");
                if (Directory.Exists(alt))
                    return alt;
            }

            return null;
        }
    }
}
