using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using HS_Reconnector.Native;
using Microsoft.Win32;

namespace HS_Reconnector.Core
{
    internal static class HearthstoneLocator
    {
        private const string HearthstoneProcessName = "Hearthstone";
        private const string LogSearchPattern = "Hearthstone.log";
        private static readonly object ForegroundCacheLock = new object();
        private static readonly long ForegroundCacheTicks = (long)(Stopwatch.Frequency * 0.15);
        private static long lastForegroundCheckTimestamp;
        private static bool lastForegroundValue;

        public static bool IsHearthstoneInForeground()
        {
            var now = Stopwatch.GetTimestamp();
            lock (ForegroundCacheLock)
            {
                if (lastForegroundCheckTimestamp != 0 && (now - lastForegroundCheckTimestamp) < ForegroundCacheTicks)
                    return lastForegroundValue;
            }

            var processId = Win32.GetForegroundProcessId();
            var isFocused = processId != 0
                && string.Equals(Path.GetFileNameWithoutExtension(Win32.TryGetProcessPath(processId)),
                    HearthstoneProcessName, StringComparison.OrdinalIgnoreCase);

            lock (ForegroundCacheLock)
            {
                lastForegroundValue = isFocused;
                lastForegroundCheckTimestamp = Stopwatch.GetTimestamp();
            }
            return isFocused;
        }

        public static bool IsHearthstoneRunning(out DateTime startedAtUtc)
        {
            startedAtUtc = DateTime.MinValue;
            var currentSessionId = Win32.CurrentSessionId;

            var processes = Process.GetProcessesByName(HearthstoneProcessName);
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        if (process.SessionId == currentSessionId && !process.HasExited)
                        {
                            startedAtUtc = process.StartTime.ToUniversalTime();
                            return true;
                        }
                    }
                    catch
                    {
                        // Process exited during inspection.
                    }
                }
                return false;
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }

        internal static bool TryNormalizeCustomDirectory(string rawPath, out string normalized)
        {
            normalized = string.Empty;
            if (string.IsNullOrWhiteSpace(rawPath))
                return true;

            var candidate = rawPath.Trim();
            while (candidate.Length >= 2 && candidate[0] == '"' && candidate[candidate.Length - 1] == '"')
                candidate = candidate.Substring(1, candidate.Length - 2).Trim();

            if (candidate.Length == 0)
                return true;

            if (candidate.IndexOfAny(Path.GetInvalidPathChars()) >= 0
                || candidate.IndexOf('*') >= 0
                || candidate.IndexOf('?') >= 0)
            {
                return false;
            }

            try
            {
                Path.GetFullPath(Path.Combine(candidate, "Logs"));
                normalized = candidate;
                return true;
            }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (PathTooLongException) { return false; }
        }

        public static string FindHearthstoneDirectory(string customDirectory = null)
        {
            if (TryNormalizeCustomDirectory(customDirectory, out var normalizedCustom)
                && !string.IsNullOrEmpty(normalizedCustom))
            {
                try
                {
                    if (Directory.Exists(Path.Combine(normalizedCustom, "Logs")))
                        return normalizedCustom;
                }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
                catch (PathTooLongException) { }
            }

            var fromProcess = TryFindFromRunningProcess();
            if (!string.IsNullOrEmpty(fromProcess))
                return fromProcess;

            var fromRegistry = TryFindFromRegistry();
            if (!string.IsNullOrEmpty(fromRegistry))
                return fromRegistry;

            foreach (var candidate in GetCommonInstallPaths())
            {
                if (!string.IsNullOrEmpty(candidate) && Directory.Exists(Path.Combine(candidate, "Logs")))
                    return candidate;
            }

            foreach (var candidate in GetCommonInstallPaths())
            {
                if (!string.IsNullOrEmpty(candidate) && Directory.Exists(candidate))
                    return candidate;
            }

            return null;
        }

        public static string FindLatestLogFile(string hearthstoneDirectory, DateTime notBeforeUtc = default)
        {
            if (!TryNormalizeCustomDirectory(hearthstoneDirectory, out var normalizedDirectory)
                || string.IsNullOrEmpty(normalizedDirectory))
            {
                return null;
            }

            string logRoot;
            try
            {
                logRoot = Path.Combine(normalizedDirectory, "Logs");
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }

            if (!Directory.Exists(logRoot))
                return null;

            DirectoryInfo[] sessions;
            try
            {
                sessions = new DirectoryInfo(logRoot).GetDirectories();
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }

            foreach (var dir in sessions.OrderByDescending(d => d.CreationTimeUtc))
            {
                try
                {
                    var logFile = dir.EnumerateFiles(LogSearchPattern)
                        .FirstOrDefault(f => f.Exists && (f.LastWriteTimeUtc >= notBeforeUtc || f.CreationTimeUtc >= notBeforeUtc));
                    if (logFile != null)
                        return logFile.FullName;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            var directLog = Path.Combine(logRoot, LogSearchPattern);
            try
            {
                return File.Exists(directLog)
                    && (File.GetLastWriteTimeUtc(directLog) >= notBeforeUtc || File.GetCreationTimeUtc(directLog) >= notBeforeUtc)
                    ? directLog
                    : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static string TryFindFromRunningProcess()
        {
            var currentSessionId = Win32.CurrentSessionId;

            var processes = Process.GetProcessesByName(HearthstoneProcessName);
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        if (process.SessionId != currentSessionId || process.HasExited)
                            continue;

                        var exePath = Win32.TryGetProcessPath(process.Id);
                        if (!string.IsNullOrEmpty(exePath))
                        {
                            var dir = Path.GetDirectoryName(exePath);
                            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                                return dir;
                        }
                    }
                    catch
                    {
                        // Ignore inaccessible or exiting process.
                    }
                }
                return null;
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }

        private static string TryFindFromRegistry()
        {
            var registryPaths = new[]
            {
                Tuple.Create(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Hearthstone"),
                Tuple.Create(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Hearthstone"),
                Tuple.Create(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Hearthstone")
            };

            foreach (var entry in registryPaths)
            {
                try
                {
                    using (var baseKey = RegistryKey.OpenBaseKey(entry.Item1, RegistryView.Registry64))
                    using (var key = baseKey.OpenSubKey(entry.Item2))
                    {
                        var location = key?.GetValue("InstallLocation") as string;
                        if (TryNormalizeCustomDirectory(location, out var normalizedLocation)
                            && !string.IsNullOrEmpty(normalizedLocation)
                            && Directory.Exists(normalizedLocation))
                            return normalizedLocation;
                    }
                }
                catch
                {
                    // Ignore registry permission errors.
                }
            }

            return null;
        }

        private static IEnumerable<string> GetCommonInstallPaths()
        {
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Hearthstone");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Hearthstone");

            DriveInfo[] drives;
            try
            {
                drives = DriveInfo.GetDrives();
            }
            catch
            {
                yield break;
            }

            foreach (var drive in drives)
            {
                string driveName;
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                        continue;
                    driveName = drive.Name;
                }
                catch
                {
                    continue;
                }

                yield return Path.Combine(driveName, "Hearthstone");
                yield return Path.Combine(driveName, "Games", "Hearthstone");
            }
        }
    }
}
