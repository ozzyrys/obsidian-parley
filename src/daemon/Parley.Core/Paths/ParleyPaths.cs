using System.Security.Cryptography;
using System.Text;

namespace Parley.Core.Paths;

public static class ParleyPaths
{
    public const string AppDataEnvVar = "PARLEY_APPDATA_DIR";

    public static string AppDataRoot => ResolveAppDataRoot();
    public static string RuntimeLockPath => GetRuntimeLockPath();
    public static string RuntimeMutexPath => GetRuntimeMutexPath();
    public static string VaultRegistryPath => GetVaultRegistryPath();

    public static string ResolveAppDataRoot(string? customAppDataRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(customAppDataRoot))
        {
            return Path.GetFullPath(customAppDataRoot);
        }

        string? envOverride = Environment.GetEnvironmentVariable(AppDataEnvVar);
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return Path.GetFullPath(envOverride);
        }

        if (OperatingSystem.IsWindows())
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                localAppData = Path.Combine(userProfile, "AppData", "Local");
            }

            return Path.GetFullPath(Path.Combine(localAppData, "Parley"));
        }

        if (OperatingSystem.IsMacOS())
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.GetFullPath(Path.Combine(home, "Library", "Application Support", "Parley"));
        }

        string? xdgDataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrWhiteSpace(xdgDataHome))
        {
            return Path.GetFullPath(Path.Combine(xdgDataHome, "parley"));
        }

        string linuxHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.GetFullPath(Path.Combine(linuxHome, ".local", "share", "parley"));
    }

    public static string GetRuntimeLockPath(string? appDataRoot = null)
        => Path.Combine(ResolveAppDataRoot(appDataRoot), "runtime.json");

    public static string GetRuntimeMutexPath(string? appDataRoot = null)
        => Path.Combine(ResolveAppDataRoot(appDataRoot), "runtime.lock");

    public static string GetVaultRegistryPath(string? appDataRoot = null)
        => Path.Combine(ResolveAppDataRoot(appDataRoot), "vaults", "registry.json");

    public static string GetVaultDataDirectory(string vaultId, string? appDataRoot = null)
    {
        ValidateIdentifier(vaultId, nameof(vaultId));
        return Path.Combine(ResolveAppDataRoot(appDataRoot), "vaults", vaultId);
    }

    public static string GetBatchesDirectory(string vaultId, string? appDataRoot = null)
        => Path.Combine(GetVaultDataDirectory(vaultId, appDataRoot), "batches");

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
        string trimmed = Path.TrimEndingDirectorySeparator(fullPath);
        return trimmed.Replace('\\', '/').Normalize(NormalizationForm.FormC);
    }

    public static string ComputeVaultId(string canonicalPath)
    {
        string normalized = NormalizeCanonicalDirectoryPath(canonicalPath);
        string toHash = OperatingSystem.IsWindows()
            ? normalized.ToLowerInvariant()
            : normalized;

        Span<byte> hash = stackalloc byte[32];
        int byteCount = Encoding.UTF8.GetByteCount(toHash);
        byte[] utf8Bytes = new byte[byteCount];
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

        string normalized = rawPath.Replace('\\', '/').Normalize(NormalizationForm.FormC);
        if (normalized.EndsWith('/'))
        {
            normalized = normalized.TrimEnd('/');
        }

        if (normalized.Length == 0)
        {
            throw new ParleyValidationException("Vault relative path must not be empty.", "invalid_path");
        }

        string[] segments = normalized.Split('/');
        foreach (string segment in segments)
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
        string rootFull = Path.TrimEndingDirectorySeparator(ResolveFinalTargetIfExists(Path.GetFullPath(rootDirectory)));
        string rootWithSep = rootFull + Path.DirectorySeparatorChar;

        string osRelative = normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
        string combined = Path.GetFullPath(Path.Combine(rootFull, osRelative));

        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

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

        foreach (char ch in id)
        {
            bool valid = (ch >= 'a' && ch <= 'z')
                || (ch >= 'A' && ch <= 'Z')
                || (ch >= '0' && ch <= '9')
                || ch == '_'
                || ch == '-';
            if (!valid)
            {
                throw new ParleyValidationException($"Identifier '{paramName}' contains invalid characters.", "invalid_identifier");
            }
        }
    }

    private static void VerifyNoSymlinkEscape(
        string rootFull,
        string rootWithSep,
        string combinedTarget,
        StringComparison pathComparison)
    {
        // Walk from target up to root checking any existing file/directory link targets
        string? current = combinedTarget;
        while (!string.IsNullOrEmpty(current) && !string.Equals(current, rootFull, pathComparison))
        {
            if (File.Exists(current))
            {
                var fileInfo = new FileInfo(current);
                if (fileInfo.LinkTarget is not null)
                {
                    FileSystemInfo? resolved = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved is null)
                    {
                        throw new ParleyValidationException(
                            "Dangling or unresolvable file symlink is not permitted.",
                            "path_traversal");
                    }

                    string resolvedFull = Path.GetFullPath(resolved.FullName);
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
                    FileSystemInfo? resolved = dirInfo.ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved is null)
                    {
                        throw new ParleyValidationException(
                            "Dangling or unresolvable directory symlink is not permitted.",
                            "path_traversal");
                    }

                    string resolvedFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved.FullName));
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
        int dotIndex = segment.IndexOf('.');
        ReadOnlySpan<char> stem = dotIndex >= 0 ? segment.AsSpan(0, dotIndex) : segment.AsSpan();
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
                    FileSystemInfo? target = dirInfo.ResolveLinkTarget(returnFinalTarget: true);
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

public static class IdGenerator
{
    private static readonly char[] CrockfordAlphabet = "0123456789abcdefghjkmnpqrstvwxyz".ToCharArray();
    private static readonly Lock StateLock = new();
    private static long _lastTimestampMs = -1;
    private static ulong _randHi;
    private static ushort _randLo;

    public static string NewThreadId() => string.Concat("thr_", NewUlid());
    public static string NewMessageId() => string.Concat("msg_", NewUlid());
    public static string NewSuggestionId() => string.Concat("sug_", NewUlid());
    public static string NewBatchId() => string.Concat("bat_", NewUlid());
    public static string NewPtySessionId() => string.Concat("pty_", NewUlid());

    public static string NewUlid()
    {
        return NewUlid(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public static string NewUlid(long unixTimeMilliseconds)
    {
        ulong randHi;
        ushort randLo;

        lock (StateLock)
        {
            if (unixTimeMilliseconds == _lastTimestampMs)
            {
                unchecked
                {
                    _randLo++;
                    if (_randLo == 0)
                    {
                        _randHi++;
                    }
                }
            }
            else
            {
                _lastTimestampMs = unixTimeMilliseconds;
                Span<byte> randomBytes = stackalloc byte[10];
                RandomNumberGenerator.Fill(randomBytes);
                _randHi = ((ulong)randomBytes[0] << 56)
                    | ((ulong)randomBytes[1] << 48)
                    | ((ulong)randomBytes[2] << 40)
                    | ((ulong)randomBytes[3] << 32)
                    | ((ulong)randomBytes[4] << 24)
                    | ((ulong)randomBytes[5] << 16)
                    | ((ulong)randomBytes[6] << 8)
                    | randomBytes[7];
                _randLo = (ushort)((randomBytes[8] << 8) | randomBytes[9]);
            }

            randHi = _randHi;
            randLo = _randLo;
        }

        Span<byte> src = stackalloc byte[16];
        ulong ts = (ulong)unixTimeMilliseconds;
        src[0] = (byte)(ts >> 40);
        src[1] = (byte)(ts >> 32);
        src[2] = (byte)(ts >> 24);
        src[3] = (byte)(ts >> 16);
        src[4] = (byte)(ts >> 8);
        src[5] = (byte)ts;

        src[6] = (byte)(randHi >> 56);
        src[7] = (byte)(randHi >> 48);
        src[8] = (byte)(randHi >> 40);
        src[9] = (byte)(randHi >> 32);
        src[10] = (byte)(randHi >> 24);
        src[11] = (byte)(randHi >> 16);
        src[12] = (byte)(randHi >> 8);
        src[13] = (byte)randHi;
        src[14] = (byte)(randLo >> 8);
        src[15] = (byte)randLo;

        Span<char> chars = stackalloc char[26];
        chars[0] = CrockfordAlphabet[(src[0] & 0b1110_0000) >> 5];
        chars[1] = CrockfordAlphabet[src[0] & 0b0001_1111];
        chars[2] = CrockfordAlphabet[(src[1] & 0b1111_1000) >> 3];
        chars[3] = CrockfordAlphabet[((src[1] & 0b0000_0111) << 2) | ((src[2] & 0b1100_0000) >> 6)];
        chars[4] = CrockfordAlphabet[(src[2] & 0b0011_1110) >> 1];
        chars[5] = CrockfordAlphabet[((src[2] & 0b0000_0001) << 4) | ((src[3] & 0b1111_0000) >> 4)];
        chars[6] = CrockfordAlphabet[((src[3] & 0b0000_1111) << 1) | ((src[4] & 0b1000_0000) >> 7)];
        chars[7] = CrockfordAlphabet[(src[4] & 0b0111_1100) >> 2];
        chars[8] = CrockfordAlphabet[((src[4] & 0b0000_0011) << 3) | ((src[5] & 0b1110_0000) >> 5)];
        chars[9] = CrockfordAlphabet[src[5] & 0b0001_1111];

        chars[10] = CrockfordAlphabet[(src[6] & 0b1111_1000) >> 3];
        chars[11] = CrockfordAlphabet[((src[6] & 0b0000_0111) << 2) | ((src[7] & 0b1100_0000) >> 6)];
        chars[12] = CrockfordAlphabet[(src[7] & 0b0011_1110) >> 1];
        chars[13] = CrockfordAlphabet[((src[7] & 0b0000_0001) << 4) | ((src[8] & 0b1111_0000) >> 4)];
        chars[14] = CrockfordAlphabet[((src[8] & 0b0000_1111) << 1) | ((src[9] & 0b1000_0000) >> 7)];
        chars[15] = CrockfordAlphabet[(src[9] & 0b0111_1100) >> 2];
        chars[16] = CrockfordAlphabet[((src[9] & 0b0000_0011) << 3) | ((src[10] & 0b1110_0000) >> 5)];
        chars[17] = CrockfordAlphabet[src[10] & 0b0001_1111];

        chars[18] = CrockfordAlphabet[(src[11] & 0b1111_1000) >> 3];
        chars[19] = CrockfordAlphabet[((src[11] & 0b0000_0111) << 2) | ((src[12] & 0b1100_0000) >> 6)];
        chars[20] = CrockfordAlphabet[(src[12] & 0b0011_1110) >> 1];
        chars[21] = CrockfordAlphabet[((src[12] & 0b0000_0001) << 4) | ((src[13] & 0b1111_0000) >> 4)];
        chars[22] = CrockfordAlphabet[((src[13] & 0b0000_1111) << 1) | ((src[14] & 0b1000_0000) >> 7)];
        chars[23] = CrockfordAlphabet[(src[14] & 0b0111_1100) >> 2];
        chars[24] = CrockfordAlphabet[((src[14] & 0b0000_0011) << 3) | ((src[15] & 0b1110_0000) >> 5)];
        chars[25] = CrockfordAlphabet[src[15] & 0b0001_1111];

        return new string(chars);
    }
}
