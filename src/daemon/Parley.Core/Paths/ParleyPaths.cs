using System.Security.Cryptography;
using System.Text;

namespace Parley.Core.Paths;

public static class ParleyPaths
{
    private const string AppDataEnvVar = "PARLEY_APPDATA_DIR";

    public static string ResolveAppDataRoot(string? customAppDataRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(customAppDataRoot))
        {
            return Path.GetFullPath(customAppDataRoot);
        }

        var envOverride = Environment.GetEnvironmentVariable(AppDataEnvVar);

        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return Path.GetFullPath(envOverride);
        }

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            if (string.IsNullOrWhiteSpace(localAppData))
            {
                var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                localAppData = Path.Combine(userProfile, "AppData", "Local");
            }

            return Path.GetFullPath(Path.Combine(localAppData, "Parley"));
        }

        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            return Path.GetFullPath(Path.Combine(home, "Library", "Application Support", "Parley"));
        }

        var xdgDataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");

        if (!string.IsNullOrWhiteSpace(xdgDataHome))
        {
            return Path.GetFullPath(Path.Combine(xdgDataHome, "parley"));
        }

        var linuxHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return Path.GetFullPath(Path.Combine(linuxHome, ".local", "share", "parley"));
    }

    public static string GetRuntimeLockPath(string? appDataRoot = null) => Path.Combine(ResolveAppDataRoot(appDataRoot), "runtime.json");

    public static string GetRuntimeMutexPath(string? appDataRoot = null) => Path.Combine(ResolveAppDataRoot(appDataRoot), "runtime.lock");

    public static string GetVaultRegistryPath(string? appDataRoot = null) => Path.Combine(ResolveAppDataRoot(appDataRoot), "vaults", "registry.json");

    public static string GetVaultDataDirectory(string vaultId, string? appDataRoot = null)
    {
        ValidateIdentifier(vaultId, nameof(vaultId));

        return Path.Combine(ResolveAppDataRoot(appDataRoot), "vaults", vaultId);
    }

    public static string GetBatchesDirectory(string vaultId, string? appDataRoot = null) => Path.Combine(GetVaultDataDirectory(vaultId, appDataRoot), "batches");

    public static string NormalizeCanonicalDirectoryPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ParleyValidationException("Directory path must not be empty.", "invalid_path");
        }

        if (path.Contains('\0', StringComparison.Ordinal))
        {
            throw new ParleyValidationException("Directory path contains invalid null character.", "invalid_path");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ParleyValidationException($"Invalid directory path '{path}'.", "invalid_path", ex);
        }

        fullPath = ResolveFinalTargetIfExists(fullPath);
        var trimmed = Path.TrimEndingDirectorySeparator(fullPath);

        return trimmed.Replace('\\', '/').Normalize(NormalizationForm.FormC);
    }

    public static string ComputeVaultId(string canonicalPath)
    {
        var normalized = NormalizeCanonicalDirectoryPath(canonicalPath);
        var toHash = OperatingSystem.IsWindows() ? normalized.ToLowerInvariant() : normalized;

        Span<byte> hash = stackalloc byte[32];
        var byteCount = Encoding.UTF8.GetByteCount(toHash);
        var utf8Bytes = new byte[byteCount];
        Encoding.UTF8.GetBytes(toHash, utf8Bytes);
        SHA256.HashData(utf8Bytes, hash);

        return string.Concat("v_", Convert.ToHexStringLower(hash[..8]));
    }

    public static string NormalizeVaultRelativePath(string rawPath, string? canonicalVaultRoot = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new ParleyValidationException("Vault relative path must not be empty.", "invalid_path");
        }

        if (rawPath.Contains('\0', StringComparison.Ordinal))
        {
            throw new ParleyValidationException("Vault relative path must not contain null characters.", "invalid_path");
        }

        if (rawPath.Contains(':', StringComparison.Ordinal))
        {
            throw new ParleyValidationException($"Vault relative path must not contain ':' (drive or alternate data stream): '{rawPath}'.", "invalid_path");
        }

        if (rawPath.StartsWith('/') || rawPath.StartsWith('\\') || Path.IsPathRooted(rawPath))
        {
            throw new ParleyValidationException($"Vault relative path must not be rooted: '{rawPath}'.", "invalid_path");
        }

        var normalized = rawPath.Replace('\\', '/').Normalize(NormalizationForm.FormC);

        if (normalized.EndsWith('/'))
        {
            normalized = normalized.TrimEnd('/');
        }

        if (normalized.Length == 0)
        {
            throw new ParleyValidationException("Vault relative path must not be empty.", "invalid_path");
        }

        var segments = normalized.Split('/');

        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
            {
                throw new ParleyValidationException($"Invalid path segment in vault relative path: '{rawPath}'.", "invalid_path");
            }

            if (segment[^1] is ' ' or '.')
            {
                throw new ParleyValidationException($"Path segment must not end with a space or period: '{rawPath}'.", "invalid_path");
            }

            if (IsWindowsReservedDeviceSegment(segment))
            {
                throw new ParleyValidationException($"Path segment uses a reserved Windows device name: '{rawPath}'.", "invalid_path");
            }
        }

        if (canonicalVaultRoot is not null)
        {
            _ = EnsureInsideRoot(canonicalVaultRoot, normalized);
        }

        return normalized;
    }

    public static string ResolveSafeVaultFilePath(string canonicalVaultRoot, string rawRelativePath, out string normalizedRelativePath)
    {
        normalizedRelativePath = NormalizeVaultRelativePath(rawRelativePath);

        return EnsureInsideRoot(canonicalVaultRoot, normalizedRelativePath);
    }

    public static string EnsureInsideRoot(string rootDirectory, string normalizedRelativePath)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(ResolveFinalTargetIfExists(Path.GetFullPath(rootDirectory)));
        var rootWithSep = rootFull + Path.DirectorySeparatorChar;

        var osRelative = normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
        var combined = Path.GetFullPath(Path.Combine(rootFull, osRelative));

        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (!combined.StartsWith(rootWithSep, pathComparison))
        {
            throw new ParleyValidationException(
                $"Resolved path '{normalizedRelativePath}' escapes root directory.",
                "path_traversal");
        }

        VerifyNoSymlinkEscape(rootFull, rootWithSep, combined, pathComparison);

        return combined;
    }

    public static void ValidateIdentifier(string id, string paramName)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ParleyValidationException($"Identifier '{paramName}' must not be empty.", "invalid_identifier");
        }

        foreach (var ch in id)
        {
            var valid = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_' || ch == '-';

            if (!valid)
            {
                throw new ParleyValidationException($"Identifier '{paramName}' contains invalid characters.", "invalid_identifier");
            }
        }
    }

    private static void VerifyNoSymlinkEscape(string rootFull, string rootWithSep, string combinedTarget, StringComparison pathComparison)
    {
        // Walk from target up to root checking any existing file/directory link targets
        var current = combinedTarget;

        while (!string.IsNullOrEmpty(current) && !string.Equals(current, rootFull, pathComparison))
        {
            if (File.Exists(current))
            {
                var fileInfo = new FileInfo(current);

                if (fileInfo.LinkTarget is not null)
                {
                    var resolved = fileInfo.ResolveLinkTarget(returnFinalTarget: true);

                    if (resolved is null)
                    {
                        throw new ParleyValidationException(
                            "Dangling or unresolvable file symlink is not permitted.",
                            "path_traversal");
                    }

                    var resolvedFull = Path.GetFullPath(resolved.FullName);

                    if (!resolvedFull.StartsWith(rootWithSep, pathComparison)
                        && !string.Equals(resolvedFull, rootFull, pathComparison))
                    {
                        throw new ParleyValidationException(
                            "Symlink target resolves outside the canonical vault root.",
                            "path_traversal");
                    }
                }
            }
            else if (Directory.Exists(current))
            {
                var dirInfo = new DirectoryInfo(current);

                if (dirInfo.LinkTarget is not null)
                {
                    var resolved = dirInfo.ResolveLinkTarget(returnFinalTarget: true);

                    if (resolved is null)
                    {
                        throw new ParleyValidationException(
                            "Dangling or unresolvable directory symlink is not permitted.",
                            "path_traversal");
                    }

                    var resolvedFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved.FullName));

                    if (!resolvedFull.StartsWith(rootWithSep, pathComparison)
                        && !string.Equals(resolvedFull, rootFull, pathComparison))
                    {
                        throw new ParleyValidationException(
                            "Directory link target resolves outside the canonical vault root.",
                            "path_traversal");
                    }
                }
            }

            current = Path.GetDirectoryName(current);
        }
    }

    private static bool IsWindowsReservedDeviceSegment(string segment)
    {
        var dotIndex = segment.IndexOf('.');
        var stem = dotIndex >= 0 ? segment.AsSpan(0, dotIndex) : segment.AsSpan();

        if (stem.Length is < 3 or > 7)
        {
            return false;
        }

        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (stem.Length == 4
            && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && stem[3] is >= '1' and <= '9')
        {
            return true;
        }

        return false;
    }

    private static string ResolveFinalTargetIfExists(string fullPath)
    {
        try
        {
            if (Directory.Exists(fullPath))
            {
                var dirInfo = new DirectoryInfo(fullPath);

                if (dirInfo.LinkTarget is not null)
                {
                    var target = dirInfo.ResolveLinkTarget(returnFinalTarget: true);

                    if (target is not null)
                    {
                        return Path.GetFullPath(target.FullName);
                    }
                }
            }
        }
        catch (IOException)
        {
            // Fall back to canonical GetFullPath if OS denies reparse resolution
        }

        return fullPath;
    }
}
