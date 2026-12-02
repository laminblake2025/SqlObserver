using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace SqlObserver.Infrastructure.Windows;

/// <summary>Reads an operator-provisioned, read-only binary secret without copying it to disk.</summary>
[SupportedOSPlatform("linux")]
internal static class MountedProtectionKey
{
    internal static byte[] Read(string path)
    {
        if (!Path.IsPathFullyQualified(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("Payload key requires an absolute, directly mounted file.");
        using var input = File.OpenRead(path);
        UnixFileMode mode = File.GetUnixFileMode(input.SafeFileHandle);
        if (input.Length != 32 || (mode != UnixFileMode.UserRead && mode != (UnixFileMode.UserRead | UnixFileMode.GroupRead)))
            throw new InvalidOperationException("Payload key requires 32 bytes and mode 0400 or 0440.");
        byte[] key = new byte[32];
        try
        {
            input.ReadExactly(key);
            return key;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }
}
