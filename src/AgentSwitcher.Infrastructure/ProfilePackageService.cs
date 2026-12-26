using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentSwitcher.Core;

namespace AgentSwitcher.Infrastructure;

public sealed class ProfilePackageService(
    IProfileRepository repository,
    ICredentialVault vault,
    IApiConnectionService apiConnections) : IProfilePackageService
{
    private static readonly byte[] MagicV1 = "AGPACK01"u8.ToArray();
    private static readonly byte[] MagicV2 = "AGPACK02"u8.ToArray();

    public const int DefaultIterationsV2 = 600_000;
    public const int LegacyIterationsV1 = 100_000;
    public const int MinIterations = 50_000;
    public const int MaxIterations = 2_000_000;
    public const long MaxPackageSizeBytes = 50 * 1024 * 1024; // 50 MB

    private const int KeySize = 32;
    private const int TagSize = 16;
    private const int NonceSize = 12;
    private const int SaltSizeV2 = 32;
    private const int SaltSizeV1 = 16;
    private const int MinSaltSize = 16;
    private const int MaxSaltSize = 64;

    public async Task<byte[]> ExportPackageBytesAsync(string password, PackageExportOptions? options = null, CancellationToken cancellationToken = default)
        => (await BuildPackageAsync(password, options, cancellationToken)).Bytes;

    private async Task<(byte[] Bytes, PackageExportSummary Summary)> BuildPackageAsync(
        string password, PackageExportOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        options ??= new PackageExportOptions();

        var allProfiles = await repository.GetProfilesAsync(cancellationToken);
        var targetProfiles = options.ProfileIds is not null
            ? allProfiles.Where(p => options.ProfileIds.Contains(p.Id)).ToList()
            : allProfiles.ToList();

        if (options.ProfilesOnly)
        {
            targetProfiles = targetProfiles.Select(p => p with
            {
                Note = "", IsActive = false, IsPaused = false, LastUsedAt = null, Status = AccountStatus.MissingCredentials
            }).ToList();
        }

        var credentials = new Dictionary<string, string>();
        foreach (var p in targetProfiles)
        {
            if (!options.ProfilesOnly && await vault.ExistsAsync(p.Id, cancellationToken))
            {
                var authBytes = await vault.ReadAsync(p.Id, cancellationToken);
                try
                {
                    if (authBytes.Length > 0)
                        credentials[p.Id.ToString()] = Convert.ToBase64String(authBytes);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(authBytes);
                }
            }
        }

        var apiProfiles = new List<ApiConnectionProfile>();
        var apiKeys = new Dictionary<string, string>();
        if (!options.ProfilesOnly && options.IncludeApiConnections)
        {
            var loadedApis = await apiConnections.GetAllAsync(cancellationToken);
            apiProfiles.AddRange(loadedApis);

            foreach (var a in apiProfiles)
            {
                if (await vault.ExistsAsync(a.Id, cancellationToken))
                {
                    var keyBytes = await vault.ReadAsync(a.Id, cancellationToken);
                    try { apiKeys[a.Id.ToString()] = Convert.ToBase64String(keyBytes); }
                    finally { CryptographicOperations.ZeroMemory(keyBytes); }
                }
                if (await vault.ExistsNamedAsync(a.Id, "usage", cancellationToken))
                {
                    var usageKeyBytes = await vault.ReadNamedAsync(a.Id, "usage", cancellationToken);
                    try { apiKeys[a.Id + "_usage"] = Convert.ToBase64String(usageKeyBytes); }
                    finally { CryptographicOperations.ZeroMemory(usageKeyBytes); }
                }
            }
        }

        int iterations = options.Iterations > 0 ? options.Iterations : DefaultIterationsV2;
        if (iterations < MinIterations || iterations > MaxIterations)
        {
            throw new ArgumentOutOfRangeException(nameof(options.Iterations), $"Iterations must be between {MinIterations} and {MaxIterations}.");
        }

        var manifest = new ProfilePackageManifest(
            Version: 2,
            ExportedAt: DateTimeOffset.UtcNow,
            AppVersion: "1.0",
            ProfileCount: targetProfiles.Count,
            ApiConnectionCount: apiProfiles.Count,
            FormatVersion: "AGPACK02",
            Kdf: "PBKDF2-HMAC-SHA256",
            Iterations: iterations);

        var data = new ExportPackageDto
        {
            Manifest = manifest,
            Profiles = targetProfiles,
            Credentials = credentials,
            ApiConnections = apiProfiles,
            ApiKeys = apiKeys,
            Settings = null
        };

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(data, PackageJsonOptions);

        var salt = RandomNumberGenerator.GetBytes(SaltSizeV2);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, KeySize);

        var ciphertext = new byte[jsonBytes.Length];
        var tag = new byte[TagSize];

        try
        {
            using var aesGcm = new AesGcm(key, TagSize);
            aesGcm.Encrypt(nonce, jsonBytes, ciphertext, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(jsonBytes);
        }

        using var ms = new MemoryStream();
        ms.Write(MagicV2);
        ms.WriteByte(0x01); // KDF Id: 1 = PBKDF2-HMAC-SHA256
        ms.Write(BitConverter.GetBytes(iterations));
        ms.WriteByte((byte)salt.Length);
        ms.Write(salt);
        ms.WriteByte((byte)nonce.Length);
        ms.Write(nonce);
        ms.WriteByte((byte)tag.Length);
        ms.Write(tag);
        ms.Write(ciphertext);

        if (ms.Length > MaxPackageSizeBytes)
            throw new InvalidOperationException("Package exceeds 50 MB. Export fewer accounts at a time.");
        return (ms.ToArray(), new PackageExportSummary(targetProfiles.Count, credentials.Count, apiProfiles.Count));
    }

    public async Task<PackageExportSummary> ExportPackageFileAsync(string filePath, string password, PackageExportOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (bytes, summary) = await BuildPackageAsync(password, options, cancellationToken);
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await File.WriteAllBytesAsync(filePath, bytes, cancellationToken);

        await repository.AddHistoryAsync("package-export", null,
            $"Exported {summary.ProfileCount} profiles, {summary.SessionCount} sessions, {summary.ApiConnectionCount} API gateways", true, cancellationToken);
        return summary;
    }

    public async Task<ProfilePackageManifest> InspectPackageFileAsync(string filePath, string password, CancellationToken cancellationToken = default)
    {
        var preview = await GetImportPreviewAsync(filePath, password, cancellationToken);
        return new ProfilePackageManifest(
            Version: preview.VersionNumber,
            ExportedAt: preview.ExportedAt,
            AppVersion: preview.AppVersion,
            ProfileCount: preview.Profiles.Count,
            ApiConnectionCount: preview.ApiConnections.Count,
            FormatVersion: preview.FormatVersion);
    }

    public async Task<PackageImportPreview> GetImportPreviewAsync(string filePath, string password, CancellationToken cancellationToken = default)
    {
        var bytes = await ReadPackageFileSafeAsync(filePath, cancellationToken);
        var decrypted = DecryptPackage(bytes, password);
        var data = decrypted.Dto;

        var localProfiles = await repository.GetProfilesAsync(cancellationToken);
        var localApis = await apiConnections.GetAllAsync(cancellationToken);

        var profilePreviews = new List<PackageProfilePreviewItem>();
        foreach (var p in data.Profiles)
        {
            var conflict = EvaluateConflict(p, localProfiles);
            bool hasCreds = data.Credentials.TryGetValue(p.Id.ToString(), out var saved) && !string.IsNullOrWhiteSpace(saved);
            var local = localProfiles.FirstOrDefault(x => x.Id == conflict.ExistingId);
            var canRestore = hasCreds && conflict.Status == ProfileImportConflictStatus.SameRealAccount &&
                await CanRestoreSessionAsync(p, local, cancellationToken);
            profilePreviews.Add(new PackageProfilePreviewItem(
                p,
                hasCreds,
                conflict.Status,
                conflict.ExistingId,
                conflict.ExistingName,
                conflict.Reason,
                canRestore));
        }

        var apiPreviews = new List<PackageApiConnectionPreviewItem>();
        foreach (var a in data.ApiConnections)
        {
            var existingApi = localApis.FirstOrDefault(x => x.Id == a.Id || string.Equals(x.DisplayName, a.DisplayName, StringComparison.OrdinalIgnoreCase));
            bool hasApiKey = data.ApiKeys.ContainsKey(a.Id.ToString());
            bool hasUsageKey = data.ApiKeys.ContainsKey(a.Id + "_usage");
            apiPreviews.Add(new PackageApiConnectionPreviewItem(
                a,
                hasApiKey,
                hasUsageKey,
                existingApi != null,
                existingApi?.Id));
        }

        string formatVersion = decrypted.FormatVersion;
        int versionNumber = decrypted.FormatVersion == "AGPACK01" ? 1 : (data.Manifest?.Version ?? 2);

        return new PackageImportPreview(
            FormatVersion: formatVersion,
            VersionNumber: versionNumber,
            ExportedAt: data.Manifest?.ExportedAt ?? DateTimeOffset.UtcNow,
            AppVersion: data.Manifest?.AppVersion ?? "1.0",
            Profiles: profilePreviews,
            ApiConnections: apiPreviews,
            IncludesApiConnections: data.ApiConnections.Count > 0,
            IncludesSettings: data.Settings != null);
    }

    public async Task<ProfilePackageManifest> ImportPackageFileAsync(string filePath, string password, CancellationToken cancellationToken = default)
    {
        var result = await ImportPackageFileWithOptionsAsync(filePath, password, null, cancellationToken);
        return result.Manifest;
    }

    public async Task<PackageImportResult> ImportPackageFileWithOptionsAsync(
        string filePath,
        string password,
        PackageImportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new PackageImportOptions();
        var bytes = await ReadPackageFileSafeAsync(filePath, cancellationToken);
        var decrypted = DecryptPackage(bytes, password);
        var data = decrypted.Dto;

        var localProfiles = (await repository.GetProfilesAsync(cancellationToken)).ToList();
        var profilesToImport = options.SelectedProfileIds is not null
            ? data.Profiles.Where(p => options.SelectedProfileIds.Contains(p.Id)).ToList()
            : data.Profiles;

        var apisToImport = options.SelectedApiConnectionIds is not null
            ? data.ApiConnections.Where(a => options.SelectedApiConnectionIds.Contains(a.Id)).ToList()
            : data.ApiConnections;

        var profileResults = new List<PackageImportItemResult>();
        var apiResults = new List<PackageImportItemResult>();

        foreach (var profile in profilesToImport)
        {
            try
            {
                var conflict = EvaluateConflict(profile, localProfiles);
                Guid targetId;
                string action;
                bool hasCreds = data.Credentials.TryGetValue(profile.Id.ToString(), out var cred64) && !string.IsNullOrWhiteSpace(cred64);

                var restoreOnly = options.RestoreMissingSessionIds?.Contains(profile.Id) == true;
                if (restoreOnly)
                {
                    var local = localProfiles.FirstOrDefault(x => x.Id == conflict.ExistingId);
                    if (!hasCreds || conflict.Status != ProfileImportConflictStatus.SameRealAccount ||
                        !await CanRestoreSessionAsync(profile, local, cancellationToken))
                    {
                        profileResults.Add(new PackageImportItemResult(conflict.ExistingId ?? profile.Id, profile.DisplayName, true, "Skipped"));
                        continue;
                    }
                }
                else if (!options.UpdateExistingProfiles && (conflict.Status != ProfileImportConflictStatus.NewAccount ||
                    localProfiles.Any(x => x.Id == profile.Id)))
                {
                    profileResults.Add(new PackageImportItemResult(conflict.ExistingId ?? profile.Id, profile.DisplayName, true, "Skipped"));
                    continue;
                }

                AccountProfile imported;
                if (conflict.Status == ProfileImportConflictStatus.SameRealAccount && conflict.ExistingId.HasValue)
                {
                    targetId = conflict.ExistingId.Value;
                    var existing = localProfiles.First(x => x.Id == targetId);
                    imported = existing with
                    {
                        Email = !restoreOnly && !string.IsNullOrWhiteSpace(profile.Email) ? profile.Email : existing.Email,
                        Fingerprint = !restoreOnly && !string.IsNullOrWhiteSpace(profile.Fingerprint) ? profile.Fingerprint : existing.Fingerprint,
                        Status = hasCreds && !existing.IsActive && existing.Status is AccountStatus.MissingCredentials or AccountStatus.ReauthRequired
                            ? AccountStatus.Available : existing.Status,
                        UpdatedAt = DateTimeOffset.UtcNow
                    };
                    action = restoreOnly ? "Restored" : "Updated";
                }
                else
                {
                    // New account or conflict imported as distinct
                    targetId = profile.Id;
                    if (localProfiles.Any(x => x.Id == targetId))
                    {
                        targetId = Guid.NewGuid();
                    }

                    // The active account belongs to the destination PC.
                    var initialStatus = hasCreds ? AccountStatus.Available : AccountStatus.MissingCredentials;
                    var cleanedNote = AccountProfileExtensions.CleanInternalAutomationMetadata(profile.Note);

                    imported = profile with
                    {
                        Id = targetId,
                        IsActive = false,
                        Status = initialStatus,
                        IsPaused = false,
                        LastUsedAt = null,
                        Note = cleanedNote,
                        UpdatedAt = DateTimeOffset.UtcNow
                    };
                    action = "Created";
                }

                if (hasCreds)
                {
                    var authBytes = Convert.FromBase64String(cred64!);
                    try
                    {
                        await vault.SaveAsync(targetId, authBytes, cancellationToken);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(authBytes);
                    }
                }

                await repository.UpsertProfileAsync(imported, cancellationToken);
                localProfiles.RemoveAll(x => x.Id == targetId);
                localProfiles.Add(imported);
                profileResults.Add(new PackageImportItemResult(targetId, profile.DisplayName, true, action));
            }
            catch (Exception ex)
            {
                profileResults.Add(new PackageImportItemResult(profile.Id, profile.DisplayName, false, "Failed", ex.Message));
            }
        }

        foreach (var api in apisToImport)
        {
            try
            {
                string? apiKey = null;
                string? usageKey = null;

                if (data.ApiKeys.TryGetValue(api.Id.ToString(), out var ak64) && !string.IsNullOrWhiteSpace(ak64))
                {
                    var keyBytes = Convert.FromBase64String(ak64);
                    try { apiKey = Encoding.UTF8.GetString(keyBytes); }
                    finally { CryptographicOperations.ZeroMemory(keyBytes); }
                }
                if (data.ApiKeys.TryGetValue(api.Id + "_usage", out var uk64) && !string.IsNullOrWhiteSpace(uk64))
                {
                    var uKeyBytes = Convert.FromBase64String(uk64);
                    try { usageKey = Encoding.UTF8.GetString(uKeyBytes); }
                    finally { CryptographicOperations.ZeroMemory(uKeyBytes); }
                }

                await apiConnections.SaveAsync(api, apiKey, usageKey, cancellationToken);
                apiResults.Add(new PackageImportItemResult(api.Id, api.DisplayName, true, "Imported"));
            }
            catch (Exception ex)
            {
                apiResults.Add(new PackageImportItemResult(api.Id, api.DisplayName, false, "Failed", ex.Message));
            }
        }

        int totalProcessed = profileResults.Count + apiResults.Count;
        int succeeded = profileResults.Count(x => x.Success) + apiResults.Count(x => x.Success);
        int failed = profileResults.Count(x => !x.Success) + apiResults.Count(x => !x.Success);

        var manifest = data.Manifest ?? new ProfilePackageManifest(
            Version: 2,
            ExportedAt: DateTimeOffset.UtcNow,
            AppVersion: "1.0",
            ProfileCount: data.Profiles.Count,
            ApiConnectionCount: data.ApiConnections.Count);

        await repository.AddHistoryAsync(
            "package-import",
            null,
            $"Imported package: {profileResults.Count(x => x.Success)} profiles, {apiResults.Count(x => x.Success)} API gateways ({failed} failed)",
            failed == 0,
            cancellationToken);

        return new PackageImportResult(
            TotalProcessed: totalProcessed,
            SucceededCount: succeeded,
            FailedCount: failed,
            ProfileResults: profileResults,
            ApiResults: apiResults,
            Manifest: manifest);
    }

    private async Task<bool> CanRestoreSessionAsync(AccountProfile incoming, AccountProfile? local, CancellationToken cancellationToken)
    {
        if (local is not { Status: AccountStatus.MissingCredentials or AccountStatus.ReauthRequired, IsActive: false } ||
            local.Provider != incoming.Provider)
            return false;

        // Never attach a session automatically on an email or display name match alone.
        var sameIdentity = !string.IsNullOrWhiteSpace(incoming.Fingerprint)
            ? string.Equals(incoming.Fingerprint, local.Fingerprint, StringComparison.OrdinalIgnoreCase)
            : local.Id == incoming.Id && string.IsNullOrWhiteSpace(local.Fingerprint) &&
              string.Equals(local.Email, incoming.Email, StringComparison.OrdinalIgnoreCase);
        return sameIdentity && !await vault.ExistsAsync(local.Id, cancellationToken);
    }

    private static (ProfileImportConflictStatus Status, Guid? ExistingId, string? ExistingName, string? Reason) EvaluateConflict(
        AccountProfile incoming,
        IReadOnlyList<AccountProfile> existingProfiles)
    {
        if (!string.IsNullOrWhiteSpace(incoming.Fingerprint))
        {
            var fpMatch = existingProfiles.FirstOrDefault(x => x.Provider == incoming.Provider && string.Equals(x.Fingerprint, incoming.Fingerprint, StringComparison.OrdinalIgnoreCase));
            if (fpMatch != null)
            {
                return (ProfileImportConflictStatus.SameRealAccount, fpMatch.Id, fpMatch.DisplayName, null);
            }
        }

        if (!string.IsNullOrWhiteSpace(incoming.Email))
        {
            var emailMatch = existingProfiles.FirstOrDefault(x => x.Provider == incoming.Provider && string.Equals(x.Email, incoming.Email, StringComparison.OrdinalIgnoreCase));
            if (emailMatch != null)
            {
                // If fingerprint is set on both and different, flag conflict (must not silently overwrite)
                if (!string.IsNullOrWhiteSpace(incoming.Fingerprint) && !string.IsNullOrWhiteSpace(emailMatch.Fingerprint) &&
                    !string.Equals(incoming.Fingerprint, emailMatch.Fingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    return (ProfileImportConflictStatus.Conflict, emailMatch.Id, emailMatch.DisplayName, "Matching email with different fingerprint");
                }

                return (ProfileImportConflictStatus.SameRealAccount, emailMatch.Id, emailMatch.DisplayName, null);
            }
        }

        var idMatch = existingProfiles.FirstOrDefault(x => x.Id == incoming.Id);
        if (idMatch != null)
        {
            if (idMatch.Provider == incoming.Provider && string.Equals(idMatch.DisplayName, incoming.DisplayName, StringComparison.OrdinalIgnoreCase))
            {
                return (ProfileImportConflictStatus.SameRealAccount, idMatch.Id, idMatch.DisplayName, null);
            }
            return (ProfileImportConflictStatus.Conflict, idMatch.Id, idMatch.DisplayName, $"ID collides with local profile '{idMatch.DisplayName}' ({idMatch.Provider})");
        }

        return (ProfileImportConflictStatus.NewAccount, null, null, null);
    }

    private static async Task<byte[]> ReadPackageFileSafeAsync(string filePath, CancellationToken cancellationToken)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
            throw new FileNotFoundException("Package file not found.", filePath);

        if (fileInfo.Length > MaxPackageSizeBytes)
            throw new InvalidDataException("Unsupported or invalid package.");

        return await File.ReadAllBytesAsync(filePath, cancellationToken);
    }

    public static DecryptedPackage DecryptPackage(byte[] packageBytes, string password)
    {
        if (packageBytes == null || packageBytes.Length > MaxPackageSizeBytes)
            throw new InvalidDataException("Unsupported or invalid package.");

        if (packageBytes.Length < 8)
            throw new InvalidDataException("Unsupported or invalid package.");

        var magicSpan = packageBytes.AsSpan(0, 8);
        byte[] salt;
        byte[] nonce;
        byte[] tag;
        byte[] ciphertext;
        int iterations;
        string formatVersion;

        if (magicSpan.SequenceEqual(MagicV2))
        {
            formatVersion = "AGPACK02";
            if (packageBytes.Length < 8 + 1 + 4 + 1 + MinSaltSize + 1 + NonceSize + 1 + TagSize + 1)
                throw new InvalidDataException("Unsupported or invalid package.");

            int offset = 8;
            byte kdfId = packageBytes[offset++];
            if (kdfId != 0x01)
                throw new InvalidDataException("Unsupported or invalid package.");

            iterations = BitConverter.ToInt32(packageBytes, offset);
            offset += 4;
            if (iterations < MinIterations || iterations > MaxIterations)
                throw new InvalidDataException("Unsupported or invalid package parameters.");

            byte saltLen = packageBytes[offset++];
            if (saltLen < MinSaltSize || saltLen > MaxSaltSize || offset + saltLen > packageBytes.Length)
                throw new InvalidDataException("Unsupported or invalid package.");
            salt = packageBytes.AsSpan(offset, saltLen).ToArray();
            offset += saltLen;

            if (offset >= packageBytes.Length)
                throw new InvalidDataException("Unsupported or invalid package.");

            byte nonceLen = packageBytes[offset++];
            if (nonceLen != NonceSize || offset + nonceLen > packageBytes.Length)
                throw new InvalidDataException("Unsupported or invalid package.");
            nonce = packageBytes.AsSpan(offset, nonceLen).ToArray();
            offset += nonceLen;

            if (offset >= packageBytes.Length)
                throw new InvalidDataException("Unsupported or invalid package.");

            byte tagLen = packageBytes[offset++];
            if (tagLen != TagSize || offset + tagLen > packageBytes.Length)
                throw new InvalidDataException("Unsupported or invalid package.");
            tag = packageBytes.AsSpan(offset, tagLen).ToArray();
            offset += tagLen;

            if (offset >= packageBytes.Length)
                throw new InvalidDataException("Unsupported or invalid package.");

            ciphertext = packageBytes.AsSpan(offset).ToArray();
            if (ciphertext.Length == 0)
                throw new InvalidDataException("Unsupported or invalid package.");
        }
        else if (magicSpan.SequenceEqual(MagicV1))
        {
            formatVersion = "AGPACK01";
            if (packageBytes.Length < 8 + SaltSizeV1 + NonceSize + TagSize + 1)
                throw new InvalidDataException("Unsupported or invalid package.");

            int offset = 8;
            salt = packageBytes.AsSpan(offset, SaltSizeV1).ToArray(); offset += SaltSizeV1;
            nonce = packageBytes.AsSpan(offset, NonceSize).ToArray(); offset += NonceSize;
            tag = packageBytes.AsSpan(offset, TagSize).ToArray(); offset += TagSize;
            ciphertext = packageBytes.AsSpan(offset).ToArray();
            iterations = LegacyIterationsV1;
        }
        else
        {
            throw new InvalidDataException("Unsupported or invalid package.");
        }

        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, KeySize);
        var plaintext = new byte[ciphertext.Length];

        try
        {
            using var aesGcm = new AesGcm(key, tag.Length);
            aesGcm.Decrypt(nonce, ciphertext, tag, plaintext);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new InvalidOperationException("Incorrect password or corrupted package.");
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException("Incorrect password or corrupted package.");
        }
        catch (Exception)
        {
            throw new InvalidOperationException("Incorrect password or corrupted package.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        try
        {
            var dto = JsonSerializer.Deserialize<ExportPackageDto>(plaintext, PackageJsonOptions);
            if (dto == null) throw new InvalidOperationException("Incorrect password or corrupted package.");
            return new DecryptedPackage
            {
                Dto = dto,
                FormatVersion = formatVersion,
                Iterations = iterations
            };
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Incorrect password or corrupted package.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static readonly JsonSerializerOptions PackageJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public sealed class DecryptedPackage
    {
        public ExportPackageDto Dto { get; set; } = null!;
        public string FormatVersion { get; set; } = "AGPACK02";
        public int Iterations { get; set; } = 600_000;
    }

    public sealed class ExportPackageDto
    {
        public ProfilePackageManifest Manifest { get; set; } = null!;
        public List<AccountProfile> Profiles { get; set; } = [];
        public Dictionary<string, string> Credentials { get; set; } = [];
        public List<ApiConnectionProfile> ApiConnections { get; set; } = [];
        public Dictionary<string, string> ApiKeys { get; set; } = [];
        public AppSettings? Settings { get; set; }
    }
}
