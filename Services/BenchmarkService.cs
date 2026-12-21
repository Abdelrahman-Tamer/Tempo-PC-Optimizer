using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Tempo.Services
{
    public sealed class BenchmarkOptions
    {
        public const long DefaultCpuPayloadBytes = 64L * 1024 * 1024;
        public const long DefaultRamBufferBytes = 64L * 1024 * 1024;
        public const int DefaultRamPasses = 16;
        public const long DefaultDiskPayloadBytes = 32L * 1024 * 1024;

        public long CpuPayloadBytes { get; init; } = DefaultCpuPayloadBytes;
        public long RamBufferBytes { get; init; } = DefaultRamBufferBytes;
        public int RamPasses { get; init; } = DefaultRamPasses;
        public long DiskPayloadBytes { get; init; } = DefaultDiskPayloadBytes;
        public int ChunkBytes { get; init; } = 1024 * 1024;
        public string TempDirectory { get; init; } = Path.GetTempPath();
    }

    public sealed record BenchmarkProgress(string Stage, int StepIndex, int TotalSteps);

    /// <summary>
    /// Honest hardware benchmark output in raw physical units only.
    /// Zero 0-100 scores, points, grades, or percentiles.
    /// </summary>
    public sealed record BenchmarkResult(
        DateTimeOffset TimestampUtc,
        double CpuSha256MbPerSec,
        double CpuElapsedMs,
        long CpuBytesProcessed,
        double RamCopyGbPerSec,
        double RamElapsedMs,
        long RamBytesCopied,
        double DiskSeqWriteMbPerSec,
        double DiskWriteElapsedMs,
        double DiskSeqReadMbPerSec,
        double DiskReadElapsedMs,
        long DiskPayloadBytes);

    public interface IBenchmarkService
    {
        Task<BenchmarkResult> RunAllAsync(
            IProgress<BenchmarkProgress>? progress = null,
            CancellationToken ct = default);

        string ExportJson(BenchmarkResult result);

        Task SaveJsonAsync(
            BenchmarkResult result,
            string filePath,
            CancellationToken ct = default);
    }

    public sealed class BenchmarkService : IBenchmarkService
    {
        private readonly BenchmarkOptions _options;
        private readonly Action<string, int>? _diskWriteHookForTest;

        public BenchmarkService(
            BenchmarkOptions? options = null,
            Action<string, int>? diskWriteHookForTest = null)
        {
            _options = options ?? new BenchmarkOptions();
            _diskWriteHookForTest = diskWriteHookForTest;
        }

        public async Task<BenchmarkResult> RunAllAsync(
            IProgress<BenchmarkProgress>? progress = null,
            CancellationToken ct = default)
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();

                progress?.Report(new BenchmarkProgress("cpu", 1, 3));
                var (cpuMbPerSec, cpuMs, cpuBytes) = RunCpuSha256(ct);

                progress?.Report(new BenchmarkProgress("ram", 2, 3));
                var (ramGbPerSec, ramMs, ramBytes) = RunRamCopy(ct);

                progress?.Report(new BenchmarkProgress("disk", 3, 3));
                var (diskWriteMbPerSec, diskWriteMs, diskReadMbPerSec, diskReadMs, diskBytes) = RunDiskSequential(ct);

                progress?.Report(new BenchmarkProgress("done", 3, 3));

                return new BenchmarkResult(
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CpuSha256MbPerSec: Math.Round(cpuMbPerSec, 1),
                    CpuElapsedMs: Math.Round(cpuMs, 1),
                    CpuBytesProcessed: cpuBytes,
                    RamCopyGbPerSec: Math.Round(ramGbPerSec, 2),
                    RamElapsedMs: Math.Round(ramMs, 1),
                    RamBytesCopied: ramBytes,
                    DiskSeqWriteMbPerSec: Math.Round(diskWriteMbPerSec, 1),
                    DiskWriteElapsedMs: Math.Round(diskWriteMs, 1),
                    DiskSeqReadMbPerSec: Math.Round(diskReadMbPerSec, 1),
                    DiskReadElapsedMs: Math.Round(diskReadMs, 1),
                    DiskPayloadBytes: diskBytes);
            }, ct);
        }

        public string ExportJson(BenchmarkResult result)
        {
            ArgumentNullException.ThrowIfNull(result);

            // Strictly PII-free payload: no username, machine name, host, IP, or filesystem paths.
            var payload = new
            {
                schemaVersion = 1,
                timestampUtc = result.TimestampUtc.ToUniversalTime().ToString("O"),
                cpuSha256 = new
                {
                    throughput = result.CpuSha256MbPerSec,
                    unit = "MB/s",
                    elapsedMs = result.CpuElapsedMs,
                    bytesProcessed = result.CpuBytesProcessed
                },
                ramCopy = new
                {
                    throughput = result.RamCopyGbPerSec,
                    unit = "GB/s",
                    elapsedMs = result.RamElapsedMs,
                    bytesCopied = result.RamBytesCopied
                },
                diskSequential = new
                {
                    writeThroughput = result.DiskSeqWriteMbPerSec,
                    writeUnit = "MB/s",
                    writeElapsedMs = result.DiskWriteElapsedMs,
                    readThroughput = result.DiskSeqReadMbPerSec,
                    readUnit = "MB/s",
                    readElapsedMs = result.DiskReadElapsedMs,
                    payloadBytes = result.DiskPayloadBytes
                }
            };

            return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        }

        public async Task SaveJsonAsync(
            BenchmarkResult result,
            string filePath,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Export path must not be empty.", nameof(filePath));

            string json = ExportJson(result);
            await File.WriteAllTextAsync(filePath, json, Encoding.UTF8, ct);
        }

        private (double MbPerSec, double ElapsedMs, long BytesProcessed) RunCpuSha256(CancellationToken ct)
        {
            int chunkSize = Math.Max(4096, _options.ChunkBytes);
            long totalBytes = Math.Max(chunkSize, _options.CpuPayloadBytes);
            byte[] buffer = CreateDeterministicPattern(chunkSize);

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var sw = Stopwatch.StartNew();
            long remaining = totalBytes;
            long processed = 0;

            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int toProcess = (int)Math.Min(buffer.Length, remaining);
                hasher.AppendData(buffer, 0, toProcess);
                remaining -= toProcess;
                processed += toProcess;
            }

            _ = hasher.GetHashAndReset();
            sw.Stop();

            double elapsedMs = Math.Max(sw.Elapsed.TotalMilliseconds, 0.001);
            double mbPerSec = (processed / (1024.0 * 1024.0)) / (elapsedMs / 1000.0);
            return (mbPerSec, elapsedMs, processed);
        }

        private (double GbPerSec, double ElapsedMs, long BytesCopied) RunRamCopy(CancellationToken ct)
        {
            int bufferSize = (int)Math.Max(64 * 1024, _options.RamBufferBytes);
            int passes = Math.Max(1, _options.RamPasses);

            byte[] src = CreateDeterministicPattern(bufferSize);
            byte[] dst = new byte[bufferSize];

            // Warm up once so first-touch page faults do not distort copy throughput.
            Buffer.BlockCopy(src, 0, dst, 0, bufferSize);

            var sw = Stopwatch.StartNew();
            long totalCopied = 0;
            for (int i = 0; i < passes; i++)
            {
                ct.ThrowIfCancellationRequested();
                Buffer.BlockCopy(src, 0, dst, 0, bufferSize);
                totalCopied += bufferSize;
            }
            sw.Stop();

            double elapsedMs = Math.Max(sw.Elapsed.TotalMilliseconds, 0.001);
            double gbPerSec = (totalCopied / (1024.0 * 1024.0 * 1024.0)) / (elapsedMs / 1000.0);
            return (gbPerSec, elapsedMs, totalCopied);
        }

        private (double WriteMbPerSec, double WriteMs, double ReadMbPerSec, double ReadMs, long PayloadBytes) RunDiskSequential(CancellationToken ct)
        {
            int chunkSize = Math.Max(4096, _options.ChunkBytes);
            long totalBytes = Math.Max(chunkSize, _options.DiskPayloadBytes);
            byte[] buffer = CreateDeterministicPattern(chunkSize);

            string tempDir = string.IsNullOrWhiteSpace(_options.TempDirectory)
                ? Path.GetTempPath()
                : _options.TempDirectory;
            Directory.CreateDirectory(tempDir);

            string tempPath = Path.Combine(tempDir, $"tempo-bench-{Guid.NewGuid():N}.tmp");

            try
            {
                var writeSw = Stopwatch.StartNew();
                long written = 0;
                int chunkIndex = 0;

                using (var fs = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: chunkSize,
                    FileOptions.SequentialScan))
                {
                    while (written < totalBytes)
                    {
                        ct.ThrowIfCancellationRequested();
                        _diskWriteHookForTest?.Invoke(tempPath, chunkIndex);
                        int toWrite = (int)Math.Min(buffer.Length, totalBytes - written);
                        fs.Write(buffer, 0, toWrite);
                        written += toWrite;
                        chunkIndex++;
                    }
                    fs.Flush(flushToDisk: true);
                }
                writeSw.Stop();

                var readSw = Stopwatch.StartNew();
                long readTotal = 0;
                byte[] readBuffer = new byte[chunkSize];

                using (var fs = new FileStream(
                    tempPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: chunkSize,
                    FileOptions.SequentialScan))
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n = fs.Read(readBuffer, 0, readBuffer.Length);
                        if (n <= 0) break;
                        readTotal += n;
                    }
                }
                readSw.Stop();

                double writeMs = Math.Max(writeSw.Elapsed.TotalMilliseconds, 0.001);
                double readMs = Math.Max(readSw.Elapsed.TotalMilliseconds, 0.001);
                double writeMbPerSec = (written / (1024.0 * 1024.0)) / (writeMs / 1000.0);
                double readMbPerSec = (readTotal / (1024.0 * 1024.0)) / (readMs / 1000.0);

                return (writeMbPerSec, writeMs, readMbPerSec, readMs, totalBytes);
            }
            finally
            {
                TryDeleteTempFile(tempPath);
            }
        }

        private static byte[] CreateDeterministicPattern(int size)
        {
            byte[] data = new byte[size];
            uint x = 0x9E3779B9u;
            for (int i = 0; i < data.Length; i++)
            {
                x ^= x << 13;
                x ^= x >> 17;
                x ^= x << 5;
                data[i] = (byte)(x & 0xFF);
            }
            return data;
        }

        private static void TryDeleteTempFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup if OS transiently holds a handle.
            }
        }
    }
}
