using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AgentSwitcher.Core;
using AgentSwitcher.Infrastructure;
using Xunit;

namespace AgentSwitcher.Tests;

public sealed class ProfilePackageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "package-tests-" + Guid.NewGuid().ToString("N"));

    public ProfilePackageTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private (SqliteProfileRepository repo, DpapiCredentialVault vault, ApiConnectionService apis, ProfilePackageService packageService, AppPaths paths) CreateEnv(string? customRoot = null)
    {
        var root = customRoot ?? Path.Combine(_root, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root, Path.Combine(root, "app.db"), Path.Combine(root, "vault"), Path.Combine(root, "backups"), Path.Combine(root, ".codex"));
        paths.EnsureDirectories();

        var repo = new SqliteProfileRepository(paths);
        repo.InitializeAsync().GetAwaiter().GetResult();
        var vault = new DpapiCredentialVault(paths);
        var apis = new ApiConnectionService(paths, vault, new HttpClient());
        apis.InitializeAsync().GetAwaiter().GetResult();
        var packageService = new ProfilePackageService(repo, vault, apis);

        return (repo, vault, apis, packageService, paths);
    }

    private static byte[] GenerateLegacyV1Fixture(string password, Guid profileId, string displayName, string email, byte[] token, AccountStatus status = AccountStatus.Available, bool isActive = true, string note = "plan=plus")
    {
        var legacyManifest = new ProfilePackageManifest(
            Version: 1,
            ExportedAt: DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
            AppVersion: "1.0",
            ProfileCount: 1,
            ApiConnectionCount: 0);

        var legacyProfile = new AccountProfile(profileId, displayName, email, note, "#176BCE", "legacy-fp-001", status, isActive, DateTimeOffset.Parse("2026-01-01T00:00:00Z"), DateTimeOffset.Parse("2026-01-01T12:00:00Z"), DateTimeOffset.Parse("2026-01-01T00:00:00Z"), AccountProvider.Codex);

        var dto = new
        {
            Manifest = legacyManifest,
            Profiles = new List<AccountProfile> { legacyProfile },
            Credentials = new Dictionary<string, string> { [profileId.ToString()] = Convert.ToBase64String(token) },
            ApiConnections = new List<ApiConnectionProfile>(),
            ApiKeys = new Dictionary<string, string>(),
            Settings = (object?)null
        };

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(dto);
        byte[] salt = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        byte[] nonce = [17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28];
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 100_000, HashAlgorithmName.SHA256, 32);

        var ciphertext = new byte[jsonBytes.Length];
        var tag = new byte[16];
        using (var aesGcm = new AesGcm(key, 16))
        {
            aesGcm.Encrypt(nonce, jsonBytes, ciphertext, tag);
        }

        using var ms = new MemoryStream();
        ms.Write("AGPACK01"u8);
        ms.Write(salt);
        ms.Write(nonce);
        ms.Write(tag);
        ms.Write(ciphertext);
        return ms.ToArray();
    }

    [Fact]
    public async Task ImmutableAGPACK01_Fixture_ImportsSuccessfully_BackwardCompatibility()
    {
        var profileId = Guid.Parse("7c9e6679-7425-40de-944b-e07fc1f90ae7");
        const string password = "ImmutableLegacyPassword123!";
        var token = "legacy-fixture-secret-token"u8.ToArray();

        var fixtureBytes = GenerateLegacyV1Fixture(password, profileId, "Immutable Legacy Codex", "legacy-fixture@example.com", token);
        var fixtureFile = Path.Combine(_root, "immutable-v1.agpack");
        await File.WriteAllBytesAsync(fixtureFile, fixtureBytes);

        var env = CreateEnv();
        var preview = await env.packageService.GetImportPreviewAsync(fixtureFile, password);
        Assert.Equal("AGPACK01", preview.FormatVersion);
        Assert.Equal(1, preview.VersionNumber);
        Assert.Single(preview.Profiles);
        Assert.Equal("Immutable Legacy Codex", preview.Profiles[0].Profile.DisplayName);
        Assert.Equal("legacy-fixture@example.com", preview.Profiles[0].Profile.Email);

        var result = await env.packageService.ImportPackageFileWithOptionsAsync(fixtureFile, password);
        Assert.Equal(1, result.SucceededCount);
        Assert.Equal(0, result.FailedCount);

        var imported = await env.repo.GetProfileAsync(profileId);
        Assert.NotNull(imported);
        Assert.Equal("Immutable Legacy Codex", imported.DisplayName);
        Assert.Equal("legacy-fixture@example.com", imported.Email);
        Assert.False(imported.IsActive); // Portable import never activates on import!
        Assert.Equal(AccountStatus.Available, imported.Status);
        Assert.Null(imported.LastUsedAt);
        Assert.True(await env.vault.ExistsAsync(profileId));
        Assert.Equal(token, await env.vault.ReadAsync(profileId));
    }

    [Fact]
    public async Task AGPACK02_NewFormat_Roundtrip_PreservesProfilesAndCredentials()
    {
        var env1 = CreateEnv();
        var now = DateTimeOffset.UtcNow;
        var p1 = new AccountProfile(Guid.NewGuid(), "Work Account", "work@example.com", "Note 1", "#176BCE", "fp1", AccountStatus.Available, true, now, null, now, AccountProvider.Codex);
        var p2 = new AccountProfile(Guid.NewGuid(), "Claude Pro", "claude@example.com", "Note 2", "#D97757", "fp2", AccountStatus.Available, false, now, null, now, AccountProvider.Claude);

        await env1.repo.UpsertProfileAsync(p1);
        await env1.repo.UpsertProfileAsync(p2);

        var token1 = "secret-token-codex"u8.ToArray();
        var token2 = "secret-token-claude"u8.ToArray();
        await env1.vault.SaveAsync(p1.Id, token1);
        await env1.vault.SaveAsync(p2.Id, token2);

        var packagePath = Path.Combine(_root, "test-backup-v2.agpack");
        const string password = "SecretMasterPassword123!";

        await env1.packageService.ExportPackageFileAsync(packagePath, password);
        Assert.True(File.Exists(packagePath));

        var rawBytes = await File.ReadAllBytesAsync(packagePath);
        Assert.Equal("AGPACK02"u8.ToArray(), rawBytes.Take(8).ToArray());

        var preview = await env1.packageService.GetImportPreviewAsync(packagePath, password);
        Assert.Equal("AGPACK02", preview.FormatVersion);
        Assert.Equal(2, preview.Profiles.Count);

        var env2 = CreateEnv();
        var importResult = await env2.packageService.ImportPackageFileWithOptionsAsync(packagePath, password);
        Assert.Equal(2, importResult.SucceededCount);
        Assert.Equal(0, importResult.FailedCount);

        var restoredP1 = await env2.repo.GetProfileAsync(p1.Id);
        Assert.NotNull(restoredP1);
        Assert.Equal("Work Account", restoredP1.DisplayName);
        Assert.False(restoredP1.IsActive); // Portable import is NOT active locally
        Assert.Equal(AccountStatus.Available, restoredP1.Status);
        Assert.True(await env2.vault.ExistsAsync(p1.Id));
        Assert.Equal(token1, await env2.vault.ReadAsync(p1.Id));
    }

    [Fact]
    public async Task NewProfileImport_NeverActivates_AndNormalizesStatus()
    {
        var env1 = CreateEnv();
        var now = DateTimeOffset.UtcNow;
        // Package has an active profile with RateLimited status, pause preference, and failover exclusion
        var p = new AccountProfile(
            Guid.NewGuid(),
            "Exported Active Profile",
            "active@test.com",
            "plan=plus;paused=true;exclude_failover=true",
            "#176BCE",
            "fp-remote-active",
            AccountStatus.RateLimited,
            IsActive: true,
            now,
            LastUsedAt: now,
            now,
            AccountProvider.Codex,
            IsPaused: true);

        await env1.repo.UpsertProfileAsync(p);
        await env1.vault.SaveAsync(p.Id, "tok1"u8.ToArray());

        var pkgPath = Path.Combine(_root, "active-source.agpack");
        await env1.packageService.ExportPackageFileAsync(pkgPath, "Pass123!");

        // Import into fresh machine
        var env2 = CreateEnv();
        var result = await env2.packageService.ImportPackageFileWithOptionsAsync(pkgPath, "Pass123!");
        Assert.Equal(1, result.SucceededCount);

        var imported = await env2.repo.GetProfileAsync(p.Id);
        Assert.NotNull(imported);
        Assert.False(imported.IsActive);
        Assert.Equal(AccountStatus.Available, imported.Status);
        Assert.False(imported.IsPaused);
        Assert.Null(imported.LastUsedAt);
        Assert.False(imported.IsExcludedFromAutoFailover());
        Assert.Equal("plan=plus", imported.Note);
    }

    [Fact]
    public async Task NewProfileImport_WithoutCredentials_InitializesToMissingCredentials()
    {
        var env1 = CreateEnv();
        var now = DateTimeOffset.UtcNow;
        // Profile in env1 has no credentials in vault
        var p = new AccountProfile(
            Guid.NewGuid(),
            "No Creds Profile",
            "nocreds@test.com",
            "",
            "#176BCE",
            "fp-nocreds",
            AccountStatus.Active,
            IsActive: true,
            now,
            null,
            now,
            AccountProvider.Codex);

        await env1.repo.UpsertProfileAsync(p);

        var pkgPath = Path.Combine(_root, "nocreds.agpack");
        await env1.packageService.ExportPackageFileAsync(pkgPath, "Pass123!");

        var env2 = CreateEnv();
        var result = await env2.packageService.ImportPackageFileWithOptionsAsync(pkgPath, "Pass123!");
        Assert.Equal(1, result.SucceededCount);

        var imported = await env2.repo.GetProfileAsync(p.Id);
        Assert.NotNull(imported);
        Assert.False(imported.IsActive);
        // Initial status reflects missing credentials
        Assert.Equal(AccountStatus.MissingCredentials, imported.Status);
    }

    [Fact]
    public async Task ExistingAccountUpdate_PreservesLocalStateAndPreferencesCompletely()
    {
        var env1 = CreateEnv();
        var now = DateTimeOffset.UtcNow;
        var originalId = Guid.NewGuid();
        // Exporting machine: Active=false, Paused=true, Name="Remote Name", Color="#000000"
        var pExport = new AccountProfile(
            originalId,
            "Remote Name",
            "user@company.com",
            "remote note",
            "#000000",
            "matching-fingerprint-xyz",
            AccountStatus.RateLimited,
            IsActive: false,
            now,
            null,
            now,
            AccountProvider.Codex,
            IsPaused: true);
        await env1.repo.UpsertProfileAsync(pExport);
        await env1.vault.SaveAsync(originalId, "fresh-token-from-export"u8.ToArray());

        var pkgPath = Path.Combine(_root, "update-existing.agpack");
        await env1.packageService.ExportPackageFileAsync(pkgPath, "Pass123!");

        // Target machine: currently Active=true, IsPaused=false, ExcludeFailover=true, Custom Name/Color/LastUsedAt
        var env2 = CreateEnv();
        var localId = Guid.NewGuid();
        var localLastUsed = now.AddMinutes(-10);
        var pLocal = new AccountProfile(
            localId,
            "My Local Primary Account",
            "user@company.com",
            "local note; exclude_failover=true",
            "#176BCE",
            "matching-fingerprint-xyz",
            AccountStatus.Active,
            IsActive: true,
            now.AddDays(-5),
            LastUsedAt: localLastUsed,
            now.AddDays(-1),
            AccountProvider.Codex,
            IsPaused: false);
        await env2.repo.UpsertProfileAsync(pLocal);
        await env2.vault.SaveAsync(localId, "old-token"u8.ToArray());

        // Perform import
        var result = await env2.packageService.ImportPackageFileWithOptionsAsync(pkgPath, "Pass123!");
        Assert.Equal(1, result.SucceededCount);
        Assert.Equal("Updated", result.ProfileResults[0].ActionTaken);

        var updated = await env2.repo.GetProfileAsync(localId);
        Assert.NotNull(updated);

        Assert.True(updated.IsActive);
        Assert.Equal(AccountStatus.Active, updated.Status);
        Assert.Equal(localLastUsed, updated.LastUsedAt);

        Assert.False(updated.IsPaused);
        Assert.True(updated.IsExcludedFromAutoFailover());

        Assert.Equal("My Local Primary Account", updated.DisplayName);
        Assert.Equal("#176BCE", updated.Color);
        Assert.Equal("local note; exclude_failover=true", updated.Note);

        var tokenInVault = await env2.vault.ReadAsync(localId);
        Assert.Equal("fresh-token-from-export"u8.ToArray(), tokenInVault);
    }

    [Fact]
    public void FreeFormNote_SurvivesInternalMetadataRemovalLosslessly()
    {
        var complexNote = "My work account; paused=true; remember VPN; exclude_failover=true; project=alpha";
        var cleaned = AccountProfileExtensions.CleanInternalAutomationMetadata(complexNote);

        Assert.DoesNotContain("paused=true", cleaned);
        Assert.DoesNotContain("exclude_failover=true", cleaned);
        Assert.Contains("My work account", cleaned);
        Assert.Contains("remember VPN", cleaned);
        Assert.Contains("project=alpha", cleaned);

        var simpleNote = "Just a regular note without any keys";
        Assert.Equal(simpleNote, AccountProfileExtensions.CleanInternalAutomationMetadata(simpleNote));
    }

    [Fact]
    public async Task LegacyAGPACK01_FollowsSameLocalStateNormalizationRules()
    {
        var profileId = Guid.NewGuid();
        const string password = "Pass!";
        var token = "tok-leg-1"u8.ToArray();

        // Construct legacy AGPACK01 with Status=Paused, IsActive=true, Note="user text; paused=true"
        var fixtureBytes = GenerateLegacyV1Fixture(
            password,
            profileId,
            "Legacy Account",
            "legacy@test.com",
            token,
            status: AccountStatus.Paused,
            isActive: true,
            note: "user text; paused=true");

        var file = Path.Combine(_root, "legacy-rules.agpack");
        await File.WriteAllBytesAsync(file, fixtureBytes);

        var env = CreateEnv();
        var result = await env.packageService.ImportPackageFileWithOptionsAsync(file, password);
        Assert.Equal(1, result.SucceededCount);

        var imported = await env.repo.GetProfileAsync(profileId);
        Assert.NotNull(imported);
        // Normalized identically to AGPACK02
        Assert.False(imported.IsActive);
        Assert.Equal(AccountStatus.Available, imported.Status);
        Assert.False(imported.IsPaused);
        Assert.Null(imported.LastUsedAt);
        Assert.Equal("user text", imported.Note);
    }

    [Fact]
    public async Task KdfBounds_OutOfRangeIterations_RejectedBeforeDerivation()
    {
        var env = CreateEnv();
        var p = new AccountProfile(Guid.NewGuid(), "User", "u@test.com", "", "#000", "fp", AccountStatus.Available, true, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);
        await env.repo.UpsertProfileAsync(p);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await env.packageService.ExportPackageBytesAsync("Pass123!", new PackageExportOptions(Iterations: 10_000));
        });

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await env.packageService.ExportPackageBytesAsync("Pass123!", new PackageExportOptions(Iterations: 10_000_000));
        });

        var legitimateBytes = await env.packageService.ExportPackageBytesAsync("Pass123!");
        var maliciousBytes = (byte[])legitimateBytes.Clone();
        // Offset 9 contains the 4-byte iterations int
        BitConverter.GetBytes(10_000_000).CopyTo(maliciousBytes, 9);

        var maliciousFile = Path.Combine(_root, "dos-iterations.agpack");
        await File.WriteAllBytesAsync(maliciousFile, maliciousBytes);

        var exHigh = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await env.packageService.GetImportPreviewAsync(maliciousFile, "Pass123!");
        });
        Assert.Equal("Unsupported or invalid package parameters.", exHigh.Message);

        // Craft package claiming 0 iterations
        BitConverter.GetBytes(0).CopyTo(maliciousBytes, 9);
        await File.WriteAllBytesAsync(maliciousFile, maliciousBytes);

        var exZero = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await env.packageService.GetImportPreviewAsync(maliciousFile, "Pass123!");
        });
        Assert.Equal("Unsupported or invalid package parameters.", exZero.Message);
    }

    [Fact]
    public async Task HeaderValidation_MalformedHeaders_RejectedFast()
    {
        var env = CreateEnv();
        var legitimateBytes = await env.packageService.ExportPackageBytesAsync("Pass123!");

        var shortBytes = legitimateBytes.Take(4).ToArray();
        var shortFile = Path.Combine(_root, "short.agpack");
        await File.WriteAllBytesAsync(shortFile, shortBytes);
        var exShort = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await env.packageService.GetImportPreviewAsync(shortFile, "Pass123!");
        });
        Assert.Equal("Unsupported or invalid package.", exShort.Message);

        var badMagicBytes = (byte[])legitimateBytes.Clone();
        "AGPACK99"u8.ToArray().CopyTo(badMagicBytes, 0);
        var badMagicFile = Path.Combine(_root, "badmagic.agpack");
        await File.WriteAllBytesAsync(badMagicFile, badMagicBytes);
        var exMagic = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await env.packageService.GetImportPreviewAsync(badMagicFile, "Pass123!");
        });
        Assert.Equal("Unsupported or invalid package.", exMagic.Message);

        var badSaltBytes = (byte[])legitimateBytes.Clone();
        badSaltBytes[13] = 0; // salt length byte set to 0
        var badSaltFile = Path.Combine(_root, "badsalt.agpack");
        await File.WriteAllBytesAsync(badSaltFile, badSaltBytes);
        var exSalt = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await env.packageService.GetImportPreviewAsync(badSaltFile, "Pass123!");
        });
        Assert.Equal("Unsupported or invalid package.", exSalt.Message);

        var badNonceBytes = (byte[])legitimateBytes.Clone();
        // offset: 8 magic + 1 kdf + 4 iter + 1 saltLen + 32 salt = 46
        badNonceBytes[46] = 20; // bad nonce length
        var badNonceFile = Path.Combine(_root, "badnonce.agpack");
        await File.WriteAllBytesAsync(badNonceFile, badNonceBytes);
        var exNonce = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await env.packageService.GetImportPreviewAsync(badNonceFile, "Pass123!");
        });
        Assert.Equal("Unsupported or invalid package.", exNonce.Message);
    }

    [Fact]
    public async Task PackageSizeLimit_OversizedFile_RejectedSafely()
    {
        var env = CreateEnv();
        var oversizedFile = Path.Combine(_root, "huge.agpack");

        await using (var fs = new FileStream(oversizedFile, FileMode.Create, FileAccess.Write))
        {
            fs.SetLength(51 * 1024 * 1024); // 51 MB
        }

        var ex = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await env.packageService.GetImportPreviewAsync(oversizedFile, "Pass123!");
        });
        Assert.Equal("Unsupported or invalid package.", ex.Message);
    }

    [Fact]
    public async Task WrongPassword_ThrowsGenericInvalidOperationException()
    {
        var env = CreateEnv();
        var p = new AccountProfile(Guid.NewGuid(), "User", "u@test.com", "", "#000", "fp", AccountStatus.Available, true, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);
        await env.repo.UpsertProfileAsync(p);

        var packagePath = Path.Combine(_root, "pwd-test.agpack");
        await env.packageService.ExportPackageFileAsync(packagePath, "CorrectPassword123!");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await env.packageService.GetImportPreviewAsync(packagePath, "WrongPassword!!!");
        });

        Assert.Equal("Incorrect password or corrupted package.", ex.Message);
    }

    [Fact]
    public async Task TamperedCiphertextOrTag_ThrowsGenericError()
    {
        var env = CreateEnv();
        var p = new AccountProfile(Guid.NewGuid(), "User", "u@test.com", "", "#000", "fp", AccountStatus.Available, true, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);
        await env.repo.UpsertProfileAsync(p);

        var packagePath = Path.Combine(_root, "tampered.agpack");
        await env.packageService.ExportPackageFileAsync(packagePath, "Secret123!");

        var bytes = await File.ReadAllBytesAsync(packagePath);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(packagePath, bytes);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await env.packageService.GetImportPreviewAsync(packagePath, "Secret123!");
        });

        Assert.Equal("Incorrect password or corrupted package.", ex.Message);
    }

    [Fact]
    public async Task AmbiguousConflict_SameEmailDifferentFingerprint_DoesNotSilentlyOverwrite()
    {
        var env1 = CreateEnv();
        var now = DateTimeOffset.UtcNow;
        var p1 = new AccountProfile(Guid.NewGuid(), "Codex 1", "same@email.com", "", "#000", "fingerprint-AAA", AccountStatus.Available, true, now, null, now, AccountProvider.Codex);
        await env1.repo.UpsertProfileAsync(p1);

        var packagePath = Path.Combine(_root, "ambiguous.agpack");
        const string password = "Pass!";
        await env1.packageService.ExportPackageFileAsync(packagePath, password);

        var env2 = CreateEnv();
        var localId = Guid.NewGuid();
        var existingDiffFp = new AccountProfile(localId, "Codex 2", "same@email.com", "", "#000", "fingerprint-BBB", AccountStatus.Available, true, now, null, now, AccountProvider.Codex);
        await env2.repo.UpsertProfileAsync(existingDiffFp);

        var preview = await env2.packageService.GetImportPreviewAsync(packagePath, password);
        Assert.Single(preview.Profiles);
        Assert.Equal(ProfileImportConflictStatus.Conflict, preview.Profiles[0].ConflictStatus);
        Assert.Equal("Matching email with different fingerprint", preview.Profiles[0].ConflictReason);

        var result = await env2.packageService.ImportPackageFileWithOptionsAsync(packagePath, password);
        Assert.Equal(1, result.SucceededCount);
        Assert.Equal("Created", result.ProfileResults[0].ActionTaken);

        var all = await env2.repo.GetProfilesAsync();
        Assert.Equal(2, all.Count);
        Assert.Contains(all, x => x.Fingerprint == "fingerprint-BBB");
        Assert.Contains(all, x => x.Fingerprint == "fingerprint-AAA");
    }

    [Fact]
    public async Task ApiConnections_EncryptedInPackage_AndSavedToLocalVault()
    {
        var env1 = CreateEnv();
        var now = DateTimeOffset.UtcNow;
        var api = new ApiConnectionProfile(Guid.NewGuid(), "OpenRouter Gateway", "https://openrouter.ai/api/v1", ApiConnectionKind.Gateway, ApiAuthScheme.Bearer, ApiTarget.Codex | ApiTarget.Claude, true, false, now, now);
        await env1.apis.SaveAsync(api, "sk-test-api-secret-key", "usage-key-secret-value");

        var packagePath = Path.Combine(_root, "api-vault.agpack");
        const string password = "ApiPassword123!";
        await env1.packageService.ExportPackageFileAsync(packagePath, password, new PackageExportOptions(IncludeApiConnections: true));

        var env2 = CreateEnv();
        var result = await env2.packageService.ImportPackageFileWithOptionsAsync(packagePath, password);
        Assert.Equal(1, result.SucceededCount);

        var loadedApi = await env2.apis.GetAsync(api.Id);
        Assert.NotNull(loadedApi);
        Assert.Equal("OpenRouter Gateway", loadedApi.DisplayName);

        Assert.True(await env2.vault.ExistsAsync(api.Id));
        Assert.True(await env2.vault.ExistsNamedAsync(api.Id, "usage"));

        var keyBytes = await env2.vault.ReadAsync(api.Id);
        var usageKeyBytes = await env2.vault.ReadNamedAsync(api.Id, "usage");
        Assert.Equal("sk-test-api-secret-key", Encoding.UTF8.GetString(keyBytes));
        Assert.Equal("usage-key-secret-value", Encoding.UTF8.GetString(usageKeyBytes));
    }

    [Fact]
    public async Task Agpack_ContainsNoUsageSnapshots_AndNoSwitchHistory()
    {
        var env = CreateEnv();
        var now = DateTimeOffset.UtcNow;
        var p = new AccountProfile(Guid.NewGuid(), "Data Test User", "user@data.com", "", "#176BCE", "fp-data-1", AccountStatus.Available, true, now, null, now, AccountProvider.Codex);
        await env.repo.UpsertProfileAsync(p);
        await env.vault.SaveAsync(p.Id, "tok-data"u8.ToArray());

        // Add quota telemetry and switch history into repository
        await env.repo.SaveUsageAsync(new UsageSnapshot(p.Id, [new QuotaWindow("primary", 18000, 75.5, now.AddHours(2), QuotaSource.Automatic)], now, true, "OK", "plus"));
        await env.repo.AddHistoryAsync("switch", p.Id, "Switched to account", true);

        var packagePath = Path.Combine(_root, "no-history.agpack");
        const string password = "Password123!";
        await env.packageService.ExportPackageFileAsync(packagePath, password, new PackageExportOptions(IncludeApiConnections: false));

        var decrypted = ProfilePackageService.DecryptPackage(await File.ReadAllBytesAsync(packagePath), password);

        // Verify decrypted payload has only profiles/credentials/apis, no usage or history tables
        Assert.Single(decrypted.Dto.Profiles);
        Assert.Single(decrypted.Dto.Credentials);
        Assert.Empty(decrypted.Dto.ApiConnections);
        Assert.Null(decrypted.Dto.Settings);

        var rawJson = JsonSerializer.Serialize(decrypted.Dto);
        Assert.DoesNotContain("UsageHistory", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HistoryEntry", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PercentLeft", rawJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExportScopes_OneAccount_SelectedAccounts_AllAccounts()
    {
        var env = CreateEnv();
        var now = DateTimeOffset.UtcNow;
        var p1 = new AccountProfile(Guid.NewGuid(), "Codex User", "c@test.com", "", "#176BCE", "fp-c", AccountStatus.Available, true, now, null, now, AccountProvider.Codex);
        var p2 = new AccountProfile(Guid.NewGuid(), "Claude User", "cl@test.com", "", "#D97757", "fp-cl", AccountStatus.Available, false, now, null, now, AccountProvider.Claude);
        var p3 = new AccountProfile(Guid.NewGuid(), "Antigravity User", "ag@test.com", "", "#4285F4", "fp-ag", AccountStatus.Available, false, now, null, now, AccountProvider.Antigravity);

        await env.repo.UpsertProfileAsync(p1);
        await env.repo.UpsertProfileAsync(p2);
        await env.repo.UpsertProfileAsync(p3);

        await env.vault.SaveAsync(p1.Id, "t1"u8.ToArray());
        await env.vault.SaveAsync(p2.Id, "t2"u8.ToArray());
        await env.vault.SaveAsync(p3.Id, "t3"u8.ToArray());

        const string pwd = "PassScope123!";

        var bytesNone = await env.packageService.ExportPackageBytesAsync(pwd, new PackageExportOptions(ProfileIds: []));
        var decNone = ProfilePackageService.DecryptPackage(bytesNone, pwd);
        Assert.Empty(decNone.Dto.Profiles);
        Assert.Empty(decNone.Dto.Credentials);

        var bytesOne = await env.packageService.ExportPackageBytesAsync(pwd, new PackageExportOptions(ProfileIds: [p2.Id]));
        var decOne = ProfilePackageService.DecryptPackage(bytesOne, pwd);
        Assert.Single(decOne.Dto.Profiles);
        Assert.Equal(p2.Id, decOne.Dto.Profiles[0].Id);
        Assert.Equal("Claude User", decOne.Dto.Profiles[0].DisplayName);
        Assert.Equal(p2.Id.ToString(), Assert.Single(decOne.Dto.Credentials).Key);

        var bytesSelected = await env.packageService.ExportPackageBytesAsync(pwd, new PackageExportOptions(ProfileIds: [p1.Id, p3.Id]));
        var decSelected = ProfilePackageService.DecryptPackage(bytesSelected, pwd);
        Assert.Equal(2, decSelected.Dto.Profiles.Count);
        Assert.Contains(decSelected.Dto.Profiles, x => x.Id == p1.Id && x.Provider == AccountProvider.Codex);
        Assert.Contains(decSelected.Dto.Profiles, x => x.Id == p3.Id && x.Provider == AccountProvider.Antigravity);
        Assert.DoesNotContain(decSelected.Dto.Profiles, x => x.Id == p2.Id);

        var bytesAll = await env.packageService.ExportPackageBytesAsync(pwd, new PackageExportOptions(ProfileIds: null));
        var decAll = ProfilePackageService.DecryptPackage(bytesAll, pwd);
        Assert.Equal(3, decAll.Dto.Profiles.Count);
    }

    [Fact]
    public async Task PlaintextHeader_ContainsNoSensitiveIdentityInformation()
    {
        var env = CreateEnv();
        var now = DateTimeOffset.UtcNow;
        var p = new AccountProfile(Guid.NewGuid(), "TopSecretDisplayName", "very_secret_email_address@classified.org", "Private user notes here", "#176BCE", "super-secret-fp-9999", AccountStatus.Available, true, now, null, now, AccountProvider.Codex);
        await env.repo.UpsertProfileAsync(p);
        await env.vault.SaveAsync(p.Id, "secret-token-payload-xyz"u8.ToArray());

        var pkgBytes = await env.packageService.ExportPackageBytesAsync("StrongPassword123!");

        // The open header length in AGPACK02 is:
        // 8 (magic) + 1 (kdf) + 4 (iter) + 1 (saltLen) + 32 (salt) + 1 (nonceLen) + 12 (nonce) + 1 (tagLen) + 16 (tag) = 76 bytes
        var headerBytes = pkgBytes.Take(76).ToArray();
        var headerAscii = Encoding.ASCII.GetString(headerBytes);
        var headerUtf8 = Encoding.UTF8.GetString(headerBytes);

        // Assert that unencrypted header contains NO plaintext identity
        Assert.DoesNotContain("TopSecretDisplayName", headerUtf8);
        Assert.DoesNotContain("very_secret_email_address", headerUtf8);
        Assert.DoesNotContain("classified.org", headerUtf8);
        Assert.DoesNotContain("Private user notes", headerUtf8);
        Assert.DoesNotContain("super-secret-fp-9999", headerUtf8);
        Assert.DoesNotContain("secret-token-payload-xyz", headerUtf8);
    }

    [Fact]
    public async Task FullTransfer_RepairsListOnlyImportWithoutChangingOtherSessions()
    {
        var source = CreateEnv();
        var target = CreateEnv();
        var now = DateTimeOffset.UtcNow;
        var account = new AccountProfile(Guid.NewGuid(), "Work", "work@example.org", "", "#176BCE",
            "work-id", AccountStatus.Active, true, now, now, now);
        var active = account with { Id = Guid.NewGuid(), Email = "home@example.org", DisplayName = "Home", Fingerprint = "home-id" };
        await target.repo.UpsertProfileAsync(active);
        await target.vault.SaveAsync(active.Id, "local-session"u8.ToArray());
        await source.repo.UpsertProfileAsync(account);
        await source.vault.SaveAsync(account.Id, "work-session"u8.ToArray());
        var file = Path.Combine(_root, "accounts.agpack");
        const string password = "1";
        var list = await source.packageService.ExportPackageFileAsync(file, password, new PackageExportOptions(ProfilesOnly: true));
        Assert.Equal(0, list.SessionCount);
        await target.packageService.ImportPackageFileAsync(file, password);
        var placeholder = (await target.repo.GetProfileAsync(account.Id))!;
        Assert.Equal(AccountStatus.MissingCredentials, placeholder.Status);
        await target.repo.UpsertProfileAsync(placeholder with { DisplayName = "Local name" });

        await source.repo.UpsertProfileAsync(active with { IsActive = false });
        await source.vault.SaveAsync(active.Id, "remote-session"u8.ToArray());
        var summary = await source.packageService.ExportPackageFileAsync(file, password);
        Assert.Equal(new PackageExportSummary(2, 2, 0), summary);
        var preview = await target.packageService.GetImportPreviewAsync(file, password);
        var repair = Assert.Single(preview.Profiles.Where(p => p.CanRestoreSession));
        Assert.Equal(account.Id, repair.Profile.Id);
        var options = new PackageImportOptions(UpdateExistingProfiles: false, RestoreMissingSessionIds: [account.Id]);
        var result = await target.packageService.ImportPackageFileWithOptionsAsync(file, password, options);
        Assert.Contains(result.ProfileResults, r => r.Id == account.Id && r.ActionTaken == "Restored");
        var profiles = await target.repo.GetProfilesAsync();
        Assert.Equal(2, profiles.Count);
        Assert.Equal(active, Assert.Single(profiles.Where(p => p.IsActive)));
        var restored = profiles.Single(p => p.Id == account.Id);
        Assert.Equal("Local name", restored.DisplayName);
        Assert.Equal(AccountStatus.Available, restored.Status);
        Assert.Equal("work-session"u8.ToArray(), await target.vault.ReadAsync(account.Id));
        Assert.Equal("local-session"u8.ToArray(), await target.vault.ReadAsync(active.Id));
        var repeated = await target.packageService.ImportPackageFileWithOptionsAsync(file, password, options);
        Assert.All(repeated.ProfileResults, r => Assert.Equal("Skipped", r.ActionTaken));
    }

    [Fact]
    public async Task RestoreMissingSession_RechecksLocalVaultAndRejectsAmbiguousMatches()
    {
        var source = CreateEnv();
        var target = CreateEnv();
        var now = DateTimeOffset.UtcNow;
        var account = new AccountProfile(Guid.NewGuid(), "Test", "user@example.org", "", "#176BCE",
            "workspace", AccountStatus.Available, false, now, null, now);
        await source.repo.UpsertProfileAsync(account);
        await source.vault.SaveAsync(account.Id, "incoming"u8.ToArray());
        var file = Path.Combine(_root, "transfer.agpack");
        await source.packageService.ExportPackageFileAsync(file, "test");
        var local = account with { Id = Guid.NewGuid(), Status = AccountStatus.MissingCredentials };
        await target.repo.UpsertProfileAsync(local with { Fingerprint = "different-workspace" });
        var preview = await target.packageService.GetImportPreviewAsync(file, "test");
        Assert.False(Assert.Single(preview.Profiles).CanRestoreSession);
        await target.repo.UpsertProfileAsync(local);
        preview = await target.packageService.GetImportPreviewAsync(file, "test");
        Assert.True(Assert.Single(preview.Profiles).CanRestoreSession);
        await target.vault.SaveAsync(local.Id, "newer-local"u8.ToArray());
        var options = new PackageImportOptions(RestoreMissingSessionIds: [account.Id]);
        var result = await target.packageService.ImportPackageFileWithOptionsAsync(file, "test", options);
        Assert.Equal("Skipped", Assert.Single(result.ProfileResults).ActionTaken);
        Assert.Equal("newer-local"u8.ToArray(), await target.vault.ReadAsync(local.Id));
        Assert.False(await target.vault.ExistsAsync(account.Id));
    }

    [Fact]
    public async Task ProfileList_AddsOnlyNewProfilesAndLeavesLocalStateUntouched()
    {
        var source = CreateEnv();
        var target = CreateEnv();
        var now = DateTimeOffset.UtcNow;
        var local = new AccountProfile(Guid.NewGuid(), "Local", "old@example.org", "private note", "#176BCE",
            "existing", AccountStatus.Active, true, now, now, now);
        var added = local with { Id = Guid.NewGuid(), DisplayName = "New", Email = "new@example.org", Fingerprint = "new" };
        await target.repo.UpsertProfileAsync(local);
        await source.repo.UpsertProfileAsync(local with { DisplayName = "Remote" });
        await source.repo.UpsertProfileAsync(added);
        await source.vault.SaveAsync(added.Id, "test-only"u8.ToArray());
        var path = Path.Combine(_root, "profiles.agpack");
        const string password = "test-pass";
        await source.packageService.ExportPackageFileAsync(path, password, new PackageExportOptions(ProfilesOnly: true));
        var preview = await target.packageService.GetImportPreviewAsync(path, password);
        Assert.All(preview.Profiles, item => { Assert.False(item.HasCredentials); Assert.Empty(item.Profile.Note); });
        var noSelection = await target.packageService.ImportPackageFileWithOptionsAsync(path, password, new PackageImportOptions([], []));
        Assert.Equal(0, noSelection.TotalProcessed);
        var options = new PackageImportOptions(UpdateExistingProfiles: false);
        await target.packageService.ImportPackageFileWithOptionsAsync(path, password, options);
        var repeat = await target.packageService.ImportPackageFileWithOptionsAsync(path, password, options);
        Assert.All(repeat.ProfileResults, r => Assert.Equal("Skipped", r.ActionTaken));
        var profiles = await target.repo.GetProfilesAsync();
        Assert.Equal(2, profiles.Count);
        Assert.Equal(local, profiles.Single(p => p.IsActive));
        Assert.Equal(AccountStatus.MissingCredentials, profiles.Single(p => p.Id == added.Id).Status);
        Assert.False(await target.vault.ExistsAsync(added.Id));
    }

    [Fact]
    public async Task SameStableIdentity_CannotCreateDuplicate_WhenSkipSelected()
    {
        var env = CreateEnv();
        var now = DateTimeOffset.UtcNow;
        var localId = Guid.NewGuid();
        var pLocal = new AccountProfile(localId, "Local Primary", "user@company.com", "local note", "#176BCE", "stable-shared-fp", AccountStatus.Available, true, now, null, now, AccountProvider.Codex);
        await env.repo.UpsertProfileAsync(pLocal);
        await env.vault.SaveAsync(localId, "local-tok"u8.ToArray());

        // Create package with same stable fingerprint but different ID and remote name
        var remoteId = Guid.NewGuid();
        var pRemote = new AccountProfile(remoteId, "Remote Name", "user@company.com", "remote note", "#000000", "stable-shared-fp", AccountStatus.Available, false, now, null, now, AccountProvider.Codex);
        var envRemote = CreateEnv();
        await envRemote.repo.UpsertProfileAsync(pRemote);
        await envRemote.vault.SaveAsync(remoteId, "remote-tok"u8.ToArray());

        var pkgPath = Path.Combine(_root, "stable-conflict.agpack");
        const string pwd = "Pass!";
        await envRemote.packageService.ExportPackageFileAsync(pkgPath, pwd);

        // Import into local environment with UpdateExistingProfiles = false (Skip)
        var result = await env.packageService.ImportPackageFileWithOptionsAsync(pkgPath, pwd, new PackageImportOptions(UpdateExistingProfiles: false));
        Assert.Equal(1, result.TotalProcessed);
        Assert.Equal("Skipped", result.ProfileResults[0].ActionTaken);

        // Ensure no duplicate account was created in app.db
        var profiles = await env.repo.GetProfilesAsync();
        Assert.Single(profiles);
        Assert.Equal(localId, profiles[0].Id);
        Assert.Equal("Local Primary", profiles[0].DisplayName);
        Assert.Equal("local-tok"u8.ToArray(), await env.vault.ReadAsync(localId));
    }

    [Fact]
    public async Task Import_NeverModifiesLiveProviderAuthFiles()
    {
        var env = CreateEnv();
        var now = DateTimeOffset.UtcNow;

        // Simulate a live .codex/auth.json file on disk
        var liveAuthFile = Path.Combine(env.paths.CodexHome, "auth.json");
        Directory.CreateDirectory(env.paths.CodexHome);
        var originalLiveContent = "{\"tokens\":{\"access_token\":\"live-untouched-token\"}}"u8.ToArray();
        await File.WriteAllBytesAsync(liveAuthFile, originalLiveContent);

        // Export a package with a different account and credential
        var p = new AccountProfile(Guid.NewGuid(), "Imported Account", "imp@test.com", "", "#176BCE", "fp-imp", AccountStatus.Available, true, now, null, now, AccountProvider.Codex);
        var envSource = CreateEnv();
        await envSource.repo.UpsertProfileAsync(p);
        await envSource.vault.SaveAsync(p.Id, "imported-secret-token"u8.ToArray());

        var pkgPath = Path.Combine(_root, "live-safety.agpack");
        const string pwd = "Pass!";
        await envSource.packageService.ExportPackageFileAsync(pkgPath, pwd);

        // Import into local environment
        var result = await env.packageService.ImportPackageFileWithOptionsAsync(pkgPath, pwd);
        Assert.Equal(1, result.SucceededCount);

        // Verify live file was NOT modified
        Assert.True(File.Exists(liveAuthFile));
        var currentLiveContent = await File.ReadAllBytesAsync(liveAuthFile);
        Assert.Equal(originalLiveContent, currentLiveContent);
    }
}
