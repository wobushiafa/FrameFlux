#if !ANDROID
using System.Security.Cryptography;
using System.Text;

namespace FrameFlux.Capture;

/// <summary>
/// OS-kernel-backed cross-process reference-counted lease store for WinUSB driver bindings.
/// Each lease holds an exclusive <see cref="FileOptions.DeleteOnClose"/> lock file under a shared
/// per-device directory so Windows automatically releases and deletes the lock file even if the
/// owning process crashes or is terminated forcefully.
/// </summary>
internal sealed class WindowsWinUsbBindingLeaseStore
{
    internal static WindowsWinUsbBindingLeaseStore Default { get; } = new(ResolveDefaultRootDirectory());

    private readonly string _rootDirectory;

    internal WindowsWinUsbBindingLeaseStore(string rootDirectory)
    {
        _rootDirectory = rootDirectory;
    }

    internal IDisposable AcquireLease(string normalizedInstanceId)
    {
        var deviceDir = GetDeviceDirectory(normalizedInstanceId);
        Directory.CreateDirectory(deviceDir);

#if NET8_0_OR_GREATER
        var pid = Environment.ProcessId;
#else
        var pid = System.Diagnostics.Process.GetCurrentProcess().Id;
#endif
        var filePath = Path.Combine(deviceDir, $"{pid}_{Guid.NewGuid():N}.lock");
        var stream = new FileStream(
            filePath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 1,
            FileOptions.DeleteOnClose);

        return new LeaseHandle(stream, deviceDir);
    }

    internal bool HasActiveLeases(string normalizedInstanceId)
    {
        var deviceDir = GetDeviceDirectory(normalizedInstanceId);
        if (!Directory.Exists(deviceDir))
        {
            return false;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(deviceDir, "*.lock");
        }
        catch
        {
            return false;
        }

        var hasLiveLease = false;
        foreach (var file in files)
        {
            try
            {
                // If opening with FileShare.None succeeds, no live process holds this file (e.g., power loss leftover);
                // opening with DeleteOnClose and disposing immediately removes the stale entry.
                using var probe = new FileStream(
                    file,
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.DeleteOnClose);
            }
            catch (FileNotFoundException)
            {
                // Already removed concurrently.
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
            catch (IOException)
            {
                hasLiveLease = true;
            }
            catch (UnauthorizedAccessException)
            {
                hasLiveLease = true;
            }
        }

        if (!hasLiveLease)
        {
            TryDeleteDirectoryIfEmpty(deviceDir);
        }

        return hasLiveLease;
    }

    private string GetDeviceDirectory(string normalizedInstanceId)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalizedInstanceId.Trim().ToUpperInvariant()));
        var sb = new StringBuilder(32);
        for (var i = 0; i < 16; i++)
        {
            sb.Append(hash[i].ToString("x2"));
        }

        return Path.Combine(_rootDirectory, sb.ToString());
    }

    private static void TryDeleteDirectoryIfEmpty(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && Directory.GetFiles(directory).Length == 0)
            {
                Directory.Delete(directory, recursive: false);
            }
        }
        catch
        {
            // Ignore race if another process just acquired a new lease in the same directory.
        }
    }

    private static string ResolveDefaultRootDirectory()
    {
        try
        {
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrWhiteSpace(programData))
            {
                var path = Path.Combine(programData, "FrameFlux", "WinUsbLeases");
                Directory.CreateDirectory(path);
                return path;
            }
        }
        catch
        {
            // Fall back to temp directory when ProgramData is unavailable.
        }

        return Path.Combine(Path.GetTempPath(), "FrameFlux", "WinUsbLeases");
    }

    private sealed class LeaseHandle : IDisposable
    {
        private readonly string _deviceDirectory;
        private FileStream? _stream;

        internal LeaseHandle(FileStream stream, string deviceDirectory)
        {
            _stream = stream;
            _deviceDirectory = deviceDirectory;
        }

        public void Dispose()
        {
            var stream = Interlocked.Exchange(ref _stream, null);
            if (stream is null)
            {
                return;
            }

            try
            {
                stream.Dispose();
            }
            finally
            {
                TryDeleteDirectoryIfEmpty(_deviceDirectory);
            }
        }
    }
}
#endif
