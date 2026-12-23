using System.Text;
#if ANDROID
using Java.Security;
#endif

namespace FrameFlux.FFmpeg;

internal static class AndroidTlsTrustStore
{
    internal const string SslCertFileEnvironmentVariable = "SSL_CERT_FILE";
    private const string DefaultBundleFileName = "frameflux-android-ca-bundle.pem";
    private const string BeginCertificateMarker = "-----BEGIN CERTIFICATE-----";
    private const string EndCertificateMarker = "-----END CERTIFICATE-----";

    private static readonly string[] DefaultAndroidCertificateDirectories =
    [
        "/apex/com.android.conscrypt/cacerts",
        "/system/etc/security/cacerts",
        "/data/misc/user/0/cacerts-added"
    ];

    private static readonly object SyncRoot = new();
    private static string? _managedBundlePath;

    /// <summary>
    /// Ensures Android's trusted CA certificates are exported into an OpenSSL-readable PEM bundle
    /// and exposed via <c>SSL_CERT_FILE</c> so FFmpeg's OpenSSL TLS backend can verify HTTPS/RTSPS
    /// certificates across Android API 24 through Android 16+.
    /// </summary>
    internal static string? EnsureConfigured()
    {
        if (!OperatingSystem.IsAndroid())
        {
            return null;
        }

        lock (SyncRoot)
        {
            return ConfigureForEnvironment(
                GetSslCertFileEnvironmentVariable,
                SetSslCertFileEnvironmentVariable,
                CreateDefaultAndroidBundle,
                ref _managedBundlePath);
        }
    }

    internal static string? ConfigureForEnvironment(
        Func<string?> getEnvironmentPath,
        Action<string> setEnvironmentPath,
        Func<string?> createBundle,
        ref string? managedBundlePath)
    {
        var current = getEnvironmentPath();
        if (!string.IsNullOrWhiteSpace(current))
        {
            if (managedBundlePath is null ||
                !string.Equals(current, managedBundlePath, StringComparison.Ordinal))
            {
                return current;
            }

            if (File.Exists(managedBundlePath))
            {
                return managedBundlePath;
            }
        }

        if (managedBundlePath is not null && File.Exists(managedBundlePath))
        {
            setEnvironmentPath(managedBundlePath);
            return managedBundlePath;
        }

        string? generatedPath;
        try
        {
            generatedPath = createBundle();
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(generatedPath) || !File.Exists(generatedPath))
        {
            return null;
        }

        managedBundlePath = generatedPath;
        setEnvironmentPath(generatedPath);
        return generatedPath;
    }

    private static string? GetSslCertFileEnvironmentVariable()
    {
        var managed = Environment.GetEnvironmentVariable(SslCertFileEnvironmentVariable);
#if ANDROID
        string? native = null;
        try
        {
            native = global::Android.Systems.Os.Getenv(SslCertFileEnvironmentVariable);
        }
        catch
        {
            // Ignore JNI/Os.Getenv failures and fall back to managed environment.
        }

        if (!string.IsNullOrWhiteSpace(managed))
        {
            // On .NET for Android (Mono), Environment.SetEnvironmentVariable may not update
            // Bionic libc's native environ table; mirror caller-supplied paths so OpenSSL sees them.
            if (string.IsNullOrWhiteSpace(native))
            {
                TrySetNativeEnvironmentVariable(managed);
            }

            return managed;
        }

        return native;
#else
        return managed;
#endif
    }

    private static void SetSslCertFileEnvironmentVariable(string path)
    {
        Environment.SetEnvironmentVariable(SslCertFileEnvironmentVariable, path);
#if ANDROID
        TrySetNativeEnvironmentVariable(path);
#endif
    }

#if ANDROID
    private static void TrySetNativeEnvironmentVariable(string path)
    {
        try
        {
            global::Android.Systems.Os.Setenv(SslCertFileEnvironmentVariable, path, overwrite: true);
        }
        catch
        {
            // Best-effort Bionic libc setenv; top-level https/rtsps calls also pass ca_file.
        }
    }
#endif

    internal static string? TryCreateBundleFromDirectories(
        IEnumerable<string> certificateDirectories,
        string outputBundlePath)
    {
        var certificates = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directory in certificateDirectories)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(directory);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                try
                {
                    var text = File.ReadAllText(file, Encoding.ASCII);
                    ExtractPemCertificates(text, certificates, seen);
                }
                catch
                {
                    // Skip unreadable entries while keeping the remaining system roots.
                }
            }
        }

        return WriteCertificatesToBundle(certificates, outputBundlePath);
    }

    internal static int ExtractPemCertificates(
        string text,
        ICollection<string> destination,
        ISet<string> seen)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var added = 0;
        var searchIndex = 0;
        while (searchIndex < text.Length)
        {
            var start = text.IndexOf(BeginCertificateMarker, searchIndex, StringComparison.Ordinal);
            if (start < 0)
            {
                break;
            }

            var end = text.IndexOf(EndCertificateMarker, start + BeginCertificateMarker.Length, StringComparison.Ordinal);
            if (end < 0)
            {
                break;
            }

            var blockEnd = end + EndCertificateMarker.Length;
            var block = NormalizePemLineEndings(text.Substring(start, blockEnd - start));
            if (seen.Add(block))
            {
                destination.Add(block);
                added++;
            }

            searchIndex = blockEnd;
        }

        return added;
    }

    internal static string FormatDerAsPem(byte[] derBytes)
    {
        RuntimeCompat.NotNull(derBytes, nameof(derBytes));
        var base64 = Convert.ToBase64String(derBytes);
        var builder = new StringBuilder(
            BeginCertificateMarker.Length + EndCertificateMarker.Length + base64.Length + (base64.Length / 64) + 4);
        builder.Append(BeginCertificateMarker).Append('\n');
        for (var offset = 0; offset < base64.Length; offset += 64)
        {
            var length = Math.Min(64, base64.Length - offset);
            builder.Append(base64, offset, length).Append('\n');
        }

        builder.Append(EndCertificateMarker);
        return builder.ToString();
    }

    private static string? CreateDefaultAndroidBundle()
    {
        var outputBundlePath = Path.Combine(GetBundleCacheDirectory(), DefaultBundleFileName);
#if ANDROID
        var fromKeyStore = TryCreateBundleFromAndroidKeyStore(outputBundlePath);
        if (fromKeyStore is not null)
        {
            return fromKeyStore;
        }
#endif
        return TryCreateBundleFromDirectories(DefaultAndroidCertificateDirectories, outputBundlePath);
    }

    private static string GetBundleCacheDirectory()
    {
#if ANDROID
        var cachePath = global::Android.App.Application.Context?.CacheDir?.AbsolutePath;
        if (!string.IsNullOrWhiteSpace(cachePath))
        {
            return cachePath;
        }
#endif
        return Path.GetTempPath();
    }

#if ANDROID
    private static string? TryCreateBundleFromAndroidKeyStore(string outputBundlePath)
    {
        try
        {
            using var keyStore = KeyStore.GetInstance("AndroidCAStore");
            if (keyStore is null)
            {
                return null;
            }

            keyStore.Load(null);
            using var aliases = keyStore.Aliases();
            if (aliases is null)
            {
                return null;
            }

            var certificates = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (aliases.HasMoreElements)
            {
                var alias = aliases.NextElement()?.ToString();
                if (string.IsNullOrWhiteSpace(alias))
                {
                    continue;
                }

                try
                {
                    using var certificate = keyStore.GetCertificate(alias);
                    var encoded = certificate?.GetEncoded();
                    if (encoded is null || encoded.Length == 0)
                    {
                        continue;
                    }

                    var pem = FormatDerAsPem(encoded);
                    if (seen.Add(pem))
                    {
                        certificates.Add(pem);
                    }
                }
                catch
                {
                    // Skip malformed or restricted entries and keep exporting remaining roots.
                }
            }

            return WriteCertificatesToBundle(certificates, outputBundlePath);
        }
        catch
        {
            return null;
        }
    }
#endif

    private static string? WriteCertificatesToBundle(
        IReadOnlyList<string> certificates,
        string outputBundlePath)
    {
        if (certificates.Count == 0)
        {
            return null;
        }

        var parentDirectory = Path.GetDirectoryName(outputBundlePath);
        if (!string.IsNullOrEmpty(parentDirectory))
        {
            Directory.CreateDirectory(parentDirectory);
        }

        var tempPath = $"{outputBundlePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.NewLine = "\n";
                foreach (var certificate in certificates)
                {
                    writer.WriteLine(certificate);
                }
            }

#if NETSTANDARD2_1
            if (File.Exists(outputBundlePath))
            {
                File.Delete(outputBundlePath);
            }

            File.Move(tempPath, outputBundlePath);
#else
            File.Move(tempPath, outputBundlePath, overwrite: true);
#endif
            return outputBundlePath;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore temp file cleanup errors.
            }

            return null;
        }
    }

    private static string NormalizePemLineEndings(string pemBlock) =>
        pemBlock.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
}
