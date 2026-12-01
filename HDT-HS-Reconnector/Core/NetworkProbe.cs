using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HS_Reconnector.Native;

namespace HS_Reconnector.Core
{
    internal static class NetworkProbe
    {
        private static readonly Regex ClientRegion = new Regex(
            @"\bRegion:[ \t]*(?<region>US|EU|KR|TW|ASIA|CN|CHINA)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex LoginAddress = new Regex(
            @"Connecting to server\.\s+address=(?<region>us|eu|kr|tw|cn)\.actual\.battle\.net\b(?=\s|:|$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static async Task<long?> MeasureAsync(IPAddress address, ushort port)
        {
            try
            {
                using (var client = new TcpClient(address.AddressFamily))
                using (var timeout = new CancellationTokenSource())
                {
                    try
                    {
                        var stopwatch = Stopwatch.StartNew();
                        var connect = client.ConnectAsync(address, port);
                        if (await Task.WhenAny(connect, Task.Delay(1500, timeout.Token)).ConfigureAwait(false) != connect)
                        {
                            // Disposing the socket aborts the outstanding connect. Observe its eventual fault.
                            _ = connect.ContinueWith(task => { var error = task.Exception; },
                                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                            return null;
                        }

                        await connect.ConfigureAwait(false);
                        return stopwatch.ElapsedMilliseconds;
                    }
                    finally
                    {
                        timeout.Cancel();
                    }
                }
            }
            catch (SocketException)
            {
                return null;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        public static string ReadRegion(string logPath)
        {
            return new RegionLogScanner().Scan(logPath, flushTrailingLine: true);
        }

        internal sealed class RegionLogScanner
        {
            private const int ReadChunkBytes = 64 * 1024;
            private const int MaxPendingLineBytes = 64 * 1024;
            private const int HeadFingerprintSize = 512;
            private const int TailFingerprintSize = 256;
            private const long MaxSpanHashBytes = 16L * 1024 * 1024;
            private const ulong FnvOffsetBasis = 14695981039346656037UL;
            private const ulong FnvPrime = 1099511628211UL;
            private static readonly byte[] RegionMarkerLower = Encoding.ASCII.GetBytes("region:");
            private static readonly byte[] LoginMarkerLower = Encoding.ASCII.GetBytes("actual.battle.net");

            private readonly byte[] pendingLineBytes = new byte[MaxPendingLineBytes];
            private readonly byte[] readBuffer = new byte[ReadChunkBytes];
            private readonly byte[] headFingerprint = new byte[HeadFingerprintSize];
            private readonly byte[] tailFingerprint = new byte[TailFingerprintSize];
            private readonly byte[] verifyBuffer = new byte[HeadFingerprintSize];
            private int pendingLineLength;
            private int headFingerprintLength;
            private int tailFingerprintLength;
            private long tailFingerprintEndOffset;
            private string currentPath;
            private long offset;
            private bool hasFileIdentity;
            private uint volumeSerial;
            private ulong fileIndex;
            private long baselineLastWriteTicks;
            private bool hasSpanHash;
            private ulong spanHashValue = FnvOffsetBasis;
            private bool discardUntilLineFeed;
            private string latestClientRegion;
            private string latestLoginRegion;

            public void Reset()
            {
                currentPath = null;
                offset = 0;
                hasFileIdentity = false;
                volumeSerial = 0;
                fileIndex = 0;
                baselineLastWriteTicks = 0;
                headFingerprintLength = 0;
                tailFingerprintLength = 0;
                tailFingerprintEndOffset = 0;
                hasSpanHash = false;
                spanHashValue = FnvOffsetBasis;
                pendingLineLength = 0;
                discardUntilLineFeed = false;
                latestClientRegion = null;
                latestLoginRegion = null;
            }

            public string Scan(string logPath, bool flushTrailingLine = false)
            {
                if (string.IsNullOrEmpty(logPath))
                {
                    Reset();
                    return null;
                }

                if (!string.Equals(currentPath, logPath, StringComparison.OrdinalIgnoreCase))
                {
                    Reset();
                    currentPath = logPath;
                }

                try
                {
                    using (var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        var fileLength = stream.Length;
                        var hasCurrentId = Win32.TryGetFileIdentity(
                            stream.SafeFileHandle,
                            out var currentVolumeSerial,
                            out var currentFileIndex,
                            out var currentLastWriteTicks);

                        if (ShouldResetForRewrite(stream, fileLength, hasCurrentId, currentVolumeSerial, currentFileIndex, currentLastWriteTicks))
                        {
                            Reset();
                            currentPath = logPath;
                        }

                        if (hasCurrentId)
                        {
                            hasFileIdentity = true;
                            volumeSerial = currentVolumeSerial;
                            fileIndex = currentFileIndex;
                            baselineLastWriteTicks = currentLastWriteTicks;
                        }

                        if (offset < fileLength)
                        {
                            stream.Seek(offset, SeekOrigin.Begin);
                            int read;
                            while ((read = stream.Read(readBuffer, 0, readBuffer.Length)) > 0)
                            {
                                var readStartOffset = offset;
                                offset += read;
                                UpdateFingerprints(readBuffer, read, readStartOffset);
                                ProcessBytes(readBuffer, read);
                            }
                        }

                        if (flushTrailingLine && !discardUntilLineFeed && pendingLineLength > 0)
                            InspectPendingLine();

                        return latestClientRegion ?? latestLoginRegion;
                    }
                }
                catch (IOException) { return latestClientRegion ?? latestLoginRegion; }
                catch (UnauthorizedAccessException) { return latestClientRegion ?? latestLoginRegion; }
                catch (ArgumentException) { return null; }
                catch (NotSupportedException) { return null; }
            }

            private bool ShouldResetForRewrite(
                FileStream stream,
                long fileLength,
                bool hasCurrentId,
                uint currentVolumeSerial,
                ulong currentFileIndex,
                long currentLastWriteTicks)
            {
                if (offset == 0 && !hasFileIdentity)
                    return false;

                if (fileLength < offset)
                    return true;

                if (hasFileIdentity && hasCurrentId
                    && (currentVolumeSerial != volumeSerial || currentFileIndex != fileIndex))
                {
                    return true;
                }

                if (!VerifyFingerprints(stream, fileLength))
                    return true;

                if (fileLength == offset && hasSpanHash && offset > 0 && offset <= MaxSpanHashBytes)
                {
                    var needsHashCheck = !hasFileIdentity
                        || !hasCurrentId
                        || currentLastWriteTicks != baselineLastWriteTicks
                        || offset <= ReadChunkBytes;
                    if (needsHashCheck && ComputeSpanHash(stream, offset) != spanHashValue)
                        return true;
                }

                return false;
            }

            private bool VerifyFingerprints(FileStream stream, long fileLength)
            {
                if (headFingerprintLength > 0)
                {
                    if (fileLength < headFingerprintLength || !MatchesSlice(stream, 0, headFingerprint, headFingerprintLength))
                        return false;
                }

                if (tailFingerprintLength > 0)
                {
                    var start = tailFingerprintEndOffset - tailFingerprintLength;
                    if (fileLength < tailFingerprintEndOffset || !MatchesSlice(stream, start, tailFingerprint, tailFingerprintLength))
                        return false;
                }

                return true;
            }

            private bool MatchesSlice(FileStream stream, long position, byte[] expected, int length)
            {
                stream.Seek(position, SeekOrigin.Begin);
                var totalRead = 0;
                while (totalRead < length)
                {
                    var read = stream.Read(verifyBuffer, totalRead, length - totalRead);
                    if (read <= 0)
                        return false;
                    totalRead += read;
                }

                for (var i = 0; i < length; i++)
                {
                    if (verifyBuffer[i] != expected[i])
                        return false;
                }

                return true;
            }

            private void UpdateFingerprints(byte[] buffer, int read, long readStartOffset)
            {
                if (headFingerprintLength < HeadFingerprintSize && readStartOffset < HeadFingerprintSize)
                {
                    var copyStart = (int)readStartOffset;
                    var canCopy = Math.Min(read, HeadFingerprintSize - copyStart);
                    if (canCopy > 0)
                    {
                        Buffer.BlockCopy(buffer, 0, headFingerprint, copyStart, canCopy);
                        headFingerprintLength = Math.Max(headFingerprintLength, copyStart + canCopy);
                    }
                }

                if (read >= TailFingerprintSize)
                {
                    Buffer.BlockCopy(buffer, read - TailFingerprintSize, tailFingerprint, 0, TailFingerprintSize);
                    tailFingerprintLength = TailFingerprintSize;
                    tailFingerprintEndOffset = readStartOffset + read;
                }
                else if (read > 0)
                {
                    var keepOld = Math.Min(tailFingerprintLength, TailFingerprintSize - read);
                    if (keepOld > 0)
                        Buffer.BlockCopy(tailFingerprint, tailFingerprintLength - keepOld, tailFingerprint, 0, keepOld);
                    Buffer.BlockCopy(buffer, 0, tailFingerprint, keepOld, read);
                    tailFingerprintLength = keepOld + read;
                    tailFingerprintEndOffset = readStartOffset + read;
                }

                if (readStartOffset == 0 && !hasSpanHash && read <= MaxSpanHashBytes)
                {
                    spanHashValue = FnvOffsetBasis;
                    hasSpanHash = true;
                }

                if (hasSpanHash)
                {
                    if (readStartOffset + read <= MaxSpanHashBytes)
                        spanHashValue = AdvanceFnv1a(spanHashValue, buffer, read);
                    else
                        hasSpanHash = false;
                }
            }

            private ulong ComputeSpanHash(FileStream stream, long length)
            {
                stream.Seek(0, SeekOrigin.Begin);
                var hash = FnvOffsetBasis;
                var remaining = length;
                while (remaining > 0)
                {
                    var toRead = (int)Math.Min(readBuffer.Length, remaining);
                    var read = stream.Read(readBuffer, 0, toRead);
                    if (read <= 0)
                        break;
                    hash = AdvanceFnv1a(hash, readBuffer, read);
                    remaining -= read;
                }
                return hash;
            }

            private static ulong AdvanceFnv1a(ulong hash, byte[] buffer, int count)
            {
                for (var i = 0; i < count; i++)
                {
                    hash ^= buffer[i];
                    hash *= FnvPrime;
                }
                return hash;
            }

            private void ProcessBytes(byte[] buffer, int count)
            {
                for (var i = 0; i < count; i++)
                {
                    var current = buffer[i];
                    if (discardUntilLineFeed)
                    {
                        if (current == (byte)'\n')
                            discardUntilLineFeed = false;
                        continue;
                    }

                    if (current == (byte)'\n')
                    {
                        InspectPendingLine();
                        continue;
                    }

                    if (pendingLineLength >= MaxPendingLineBytes)
                    {
                        pendingLineLength = 0;
                        discardUntilLineFeed = true;
                        continue;
                    }

                    pendingLineBytes[pendingLineLength++] = current;
                }
            }

            private void InspectPendingLine()
            {
                var length = pendingLineLength;
                if (length > 0 && pendingLineBytes[length - 1] == (byte)'\r')
                    length--;

                if (length > 0 && (ContainsAsciiIgnoreCase(pendingLineBytes, length, RegionMarkerLower)
                    || ContainsAsciiIgnoreCase(pendingLineBytes, length, LoginMarkerLower)))
                {
                    var line = Encoding.UTF8.GetString(pendingLineBytes, 0, length);
                    var clientRegions = ClientRegion.Matches(line);
                    if (clientRegions.Count > 0)
                        latestClientRegion = NormalizeRegion(clientRegions[clientRegions.Count - 1].Groups["region"].Value);

                    var loginMatches = LoginAddress.Matches(line);
                    if (loginMatches.Count > 0)
                        latestLoginRegion = NormalizeRegion(loginMatches[loginMatches.Count - 1].Groups["region"].Value);
                }

                pendingLineLength = 0;
            }

            private static bool ContainsAsciiIgnoreCase(byte[] text, int length, byte[] lowerMarker)
            {
                if (length < lowerMarker.Length)
                    return false;

                var lastStart = length - lowerMarker.Length;
                for (var start = 0; start <= lastStart; start++)
                {
                    var matches = true;
                    for (var i = 0; i < lowerMarker.Length; i++)
                    {
                        var ch = text[start + i];
                        if (ch >= (byte)'A' && ch <= (byte)'Z')
                            ch = (byte)(ch + 32);
                        if (ch == lowerMarker[i])
                            continue;
                        matches = false;
                        break;
                    }

                    if (matches)
                        return true;
                }

                return false;
            }
        }

        private static string NormalizeRegion(string region)
        {
            switch (region.ToUpperInvariant())
            {
                case "KR":
                case "TW":
                case "ASIA": return "ASIA";
                case "CN":
                case "CHINA": return "CHINA";
                case "US": return "US";
                case "EU": return "EU";
                default: return null;
            }
        }
    }
}
