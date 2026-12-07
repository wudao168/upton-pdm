using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Upton.Pdm.SolidWorks;

// Some installations present a different CAD read view inside SolidWorks.
// The archive worker can verify the same, write-locked file's stored bytes.
internal sealed class WorkspaceStorageFingerprintReader : IDisposable
{
    private readonly SemaphoreSlim requests = new SemaphoreSlim(1);
    private readonly object sync = new object();
    private Process worker;
    private bool disposed;
    private bool rejectionRecorded;

    internal async Task<bool> MatchesAsync(string path, string identity, long length, string sha256, CancellationToken token)
    {
        await requests.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var reader = GetWorker();
            if (reader == null)
            {
                RecordRejection("无法启动独立校验工作器：" + typeof(PdmAddin).Assembly.Location);
                return false;
            }
            reader.StandardInput.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(path)));
            var response = reader.StandardOutput.ReadLineAsync();
            if (await Task.WhenAny(response, Task.Delay(TimeSpan.FromSeconds(15), token)).ConfigureAwait(false) != response)
            {
                StopWorker();
                token.ThrowIfCancellationRequested();
                PluginDiagnosticLog.Record("工作区存储校验", "独立文件校验未在规定时间内完成。");
                return false;
            }
            token.ThrowIfCancellationRequested();
            var result = await response.ConfigureAwait(false);
            var expected = FormFingerprint(identity, length, sha256);
            if (string.Equals(result, expected, StringComparison.OrdinalIgnoreCase)) return true;
            RecordRejection($"任务工作器={reader.Id}；期望={expected}；返回={result ?? "无结果"}");
            if (result == null) StopWorker();
            return false;
        }
        catch (Exception error) when (error is IOException || error is InvalidOperationException || error is System.ComponentModel.Win32Exception)
        {
            StopWorker();
            PluginDiagnosticLog.Record("工作区存储校验", error.Message);
            return false;
        }
        finally { requests.Release(); }
    }

    internal static string FormFingerprint(string identity, long length, string hash) =>
        identity + " " + length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + hash;

    private void RecordRejection(string message)
    {
        if (rejectionRecorded) return;
        rejectionRecorded = true;
        PluginDiagnosticLog.Record("工作区存储校验", message);
    }

    private Process GetWorker()
    {
        lock (sync)
        {
            if (disposed) return null;
            if (worker != null && !worker.HasExited) return worker;
            worker?.Dispose();
            worker = null;
            var directory = Path.GetDirectoryName(typeof(PdmAddin).Assembly.Location);
            var executable = Path.Combine(directory, "Upton.Pdm.CadArchiveWorker.exe");
            if (!File.Exists(executable)) return null;
            worker = Process.Start(new ProcessStartInfo(executable, "--workspace-fingerprints")
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            });
            return worker;
        }
    }

    private void StopWorker()
    {
        lock (sync)
        {
            if (worker == null) return;
            try { worker.StandardInput.Close(); }
            catch (IOException) { }
            finally { worker.Dispose(); worker = null; }
        }
    }

    public void Dispose()
    {
        lock (sync) disposed = true;
        StopWorker();
    }
}

public sealed partial class PdmAddin
{
    // Only the worker's inherited standard input/output are used. It reads files
    // with the current user's ordinary access and returns no file content.
    public static int RunWorkspaceFingerprintWorker()
    {
        string request;
        while ((request = Console.ReadLine()) != null)
        {
            try
            {
                var path = Encoding.UTF8.GetString(Convert.FromBase64String(request));
                if (!Path.IsPathRooted(path) || !string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase)
                    || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                {
                    Console.WriteLine("rejected");
                    continue;
                }
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var identity = ArchiveFileFingerprint.HeldFileIdentity(file);
                var hash = ArchiveFileFingerprint.ReadHeldFile(file, CancellationToken.None, out var length);
                Console.WriteLine(WorkspaceStorageFingerprintReader.FormFingerprint(identity, length, hash));
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException
                || error is FormatException || error is NotSupportedException || error is System.ComponentModel.Win32Exception)
            {
                Console.WriteLine($"unavailable {error.GetType().Name} {error.HResult:X8}");
            }
        }
        return 0;
    }
}
