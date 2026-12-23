using System.Text;
using Xunit;

namespace FrameFlux.FFmpeg.Tests;

public sealed class AndroidTlsTrustStoreTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(),
        "frameflux-android-tls-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void TryCreateBundleFromDirectories_ExtractsPemBlocksAndDeduplicatesAcrossDirectories()
    {
        var apexDir = Path.Combine(_tempDirectory, "apex");
        var systemDir = Path.Combine(_tempDirectory, "system");
        Directory.CreateDirectory(apexDir);
        Directory.CreateDirectory(systemDir);

        var certA = AndroidTlsTrustStore.FormatDerAsPem(Encoding.ASCII.GetBytes("test-cert-a-payload"));
        var certB = AndroidTlsTrustStore.FormatDerAsPem(Encoding.ASCII.GetBytes("test-cert-b-payload"));

        // Android .0 files often include human-readable OpenSSL metadata around the PEM block.
        File.WriteAllText(
            Path.Combine(apexDir, "11111111.0"),
            "Certificate:\n    Data:\n" + certA + "\nSHA1 Fingerprint=AA:BB\n",
            Encoding.ASCII);
        File.WriteAllText(
            Path.Combine(systemDir, "11111111.0"),
            certA.Replace("\n", "\r\n", StringComparison.Ordinal),
            Encoding.ASCII);
        File.WriteAllText(
            Path.Combine(systemDir, "22222222.0"),
            certB,
            Encoding.ASCII);
        File.WriteAllText(
            Path.Combine(systemDir, "ignored.txt"),
            "not a certificate",
            Encoding.ASCII);

        var outputPath = Path.Combine(_tempDirectory, "cache", "bundle.pem");
        var result = AndroidTlsTrustStore.TryCreateBundleFromDirectories(
            [Path.Combine(_tempDirectory, "missing"), apexDir, systemDir],
            outputPath);

        Assert.Equal(outputPath, result);
        Assert.True(File.Exists(outputPath));

        var content = File.ReadAllText(outputPath, Encoding.UTF8);
        Assert.Equal(2, CountOccurrences(content, "-----BEGIN CERTIFICATE-----"));
        Assert.Equal(2, CountOccurrences(content, "-----END CERTIFICATE-----"));
        Assert.DoesNotContain("SHA1 Fingerprint", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", content, StringComparison.Ordinal);
        Assert.Contains(certA, content, StringComparison.Ordinal);
        Assert.Contains(certB, content, StringComparison.Ordinal);
    }

    [Fact]
    public void TryCreateBundleFromDirectories_ReturnsNullWhenNoCertificatesFound()
    {
        var emptyDir = Path.Combine(_tempDirectory, "empty");
        Directory.CreateDirectory(emptyDir);
        var outputPath = Path.Combine(_tempDirectory, "bundle.pem");

        var result = AndroidTlsTrustStore.TryCreateBundleFromDirectories([emptyDir], outputPath);

        Assert.Null(result);
        Assert.False(File.Exists(outputPath));
    }

    [Fact]
    public void ConfigureForEnvironment_PreservesCallerProvidedSslCertFile()
    {
        var envValue = "/custom/ca-bundle.pem";
        string? managedPath = null;
        var createCalls = 0;

        var result = AndroidTlsTrustStore.ConfigureForEnvironment(
            () => envValue,
            value => envValue = value,
            () =>
            {
                createCalls++;
                return Path.Combine(_tempDirectory, "unused.pem");
            },
            ref managedPath);

        Assert.Equal("/custom/ca-bundle.pem", result);
        Assert.Equal(0, createCalls);
        Assert.Null(managedPath);
    }

    [Fact]
    public void ConfigureForEnvironment_RegeneratesManagedBundleIfCacheFileWasEvicted()
    {
        Directory.CreateDirectory(_tempDirectory);
        var bundlePath = Path.Combine(_tempDirectory, "managed-ca.pem");
        string? envValue = null;
        string? managedPath = null;
        var createCalls = 0;

        string CreateBundle()
        {
            createCalls++;
            File.WriteAllText(bundlePath, AndroidTlsTrustStore.FormatDerAsPem([1, 2, 3, 4]) + "\n");
            return bundlePath;
        }

        var first = AndroidTlsTrustStore.ConfigureForEnvironment(
            () => envValue,
            value => envValue = value,
            CreateBundle,
            ref managedPath);

        Assert.Equal(bundlePath, first);
        Assert.Equal(bundlePath, envValue);
        Assert.Equal(1, createCalls);

        // Second call reuses existing bundle without recreating.
        var second = AndroidTlsTrustStore.ConfigureForEnvironment(
            () => envValue,
            value => envValue = value,
            CreateBundle,
            ref managedPath);

        Assert.Equal(bundlePath, second);
        Assert.Equal(1, createCalls);

        // Simulate Android OS purging the app cache directory.
        File.Delete(bundlePath);

        var third = AndroidTlsTrustStore.ConfigureForEnvironment(
            () => envValue,
            value => envValue = value,
            CreateBundle,
            ref managedPath);

        Assert.Equal(bundlePath, third);
        Assert.True(File.Exists(bundlePath));
        Assert.Equal(2, createCalls);
    }

    [Fact]
    public void FormatDerAsPem_WrapsBase64At64Characters()
    {
        var der = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        var pem = AndroidTlsTrustStore.FormatDerAsPem(der);
        var lines = pem.Split('\n');

        Assert.Equal("-----BEGIN CERTIFICATE-----", lines[0]);
        Assert.Equal("-----END CERTIFICATE-----", lines[^1]);
        foreach (var bodyLine in lines[1..^2])
        {
            Assert.Equal(64, bodyLine.Length);
        }

        var decoded = Convert.FromBase64String(string.Concat(lines[1..^1]));
        Assert.Equal(der, decoded);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private static int CountOccurrences(string source, string marker)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(marker, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += marker.Length;
        }

        return count;
    }
}
