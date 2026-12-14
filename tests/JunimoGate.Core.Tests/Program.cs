using System.Net;
using JunimoGate.Core;
using JunimoGate.Tests;
using JunimoGate.App;

var digest1 = Sha256Digest.Parse(new string('1', 64));
var digest2 = Sha256Digest.Parse(new string('2', 64));
var digest3 = Sha256Digest.Parse(new string('3', 64));

return TestHarness.Run(
    ("SMAPI logs parse levels, multiline messages, and critical errors", () =>
    {
        var parsed = ProductLogParser.ParseSmapi("""
            [12:00:00 TRACE SMAPI] trace
            [12:00:01 DEBUG Mod A] debug
            [12:00:02 INFO  SMAPI] info
            [12:00:03 ALERT SMAPI] alert
            [12:00:04 WARN  Mod B] warning
            [12:00:05 ERROR Mod C] failed
              at Mod.Entry()
            [12:00:06 CRITICAL game] crashed
            """);

        TestHarness.Equal(7, parsed.Entries.Count);
        TestHarness.Equal(ProductLogLevel.Trace, parsed.Entries[0].Level);
        TestHarness.Equal(ProductLogLevel.Alert, parsed.Entries[3].Level);
        TestHarness.Equal("failed\n  at Mod.Entry()", parsed.Entries[5].Message);
        TestHarness.Equal(
            "[12:00:05 ERROR Mod C] failed\n  at Mod.Entry()",
            parsed.Entries[5].RawText);
        TestHarness.Equal(1, parsed.WarningCount);
        TestHarness.Equal(2, parsed.ErrorCount);
    }),
    ("SMAPI tail preserves a partial leading continuation", () =>
    {
        var parsed = ProductLogParser.ParseSmapi("""
              at Missing.Header()
              at Another.Frame()
            [12:00:01 INFO SMAPI] recovered
            """);

        TestHarness.Equal(2, parsed.Entries.Count);
        TestHarness.True(parsed.Entries[0].IsPartial);
        TestHarness.Equal(ProductLogLevel.Unknown, parsed.Entries[0].Level);
        TestHarness.True(parsed.Entries[0].Message.Contains("Another.Frame", StringComparison.Ordinal));
        TestHarness.Equal(
            "  at Missing.Header()\n  at Another.Frame()",
            parsed.Entries[0].RawText);
        TestHarness.Equal("recovered", parsed.Entries[1].Message);
    }),
    ("SMAPI severity uses headers and folds adjacent repeats", () =>
    {
        var parsed = ProductLogParser.ParseSmapi("""
            [12:00:00 INFO SMAPI] body contains ERROR and WARN
            [12:00:01 WARN Mod A] repeated
            [12:00:02 WARN Mod A] repeated
            """);

        TestHarness.Equal(2, parsed.Entries.Count);
        TestHarness.Equal(2, parsed.Entries[1].RepeatCount);
        TestHarness.Equal(
            "[12:00:01 WARN Mod A] repeated\n[12:00:02 WARN Mod A] repeated",
            parsed.Entries[1].RawText);
        TestHarness.Equal(2, parsed.WarningCount);
        TestHarness.Equal(0, parsed.ErrorCount);
    }),
    ("Product JSONL skips malformed tails and keeps exceptions", () =>
    {
        var parsed = ProductLogParser.ParseJsonLines("""
            partial-json
            {"timestampUtc":"2026-08-11T12:00:00+00:00","level":"warn","process":"launcher","tag":"JunimoGate.Test","message":"warning","exception":"System.Exception: details"}
            {"timestampUtc":"2026-08-11T12:00:01+00:00","level":"error","process":"launcher","tag":"JunimoGate.Test","message":"failed","exception":null}
            """);

        TestHarness.Equal(2, parsed.Entries.Count);
        TestHarness.Equal("JunimoGate.Test", parsed.Entries[0].Source);
        TestHarness.True(parsed.Entries[0].RawText.StartsWith("{\"timestampUtc\"", StringComparison.Ordinal));
        TestHarness.True(parsed.Entries[0].Message.Contains("System.Exception: details", StringComparison.Ordinal));
        TestHarness.Equal(1, parsed.WarningCount);
        TestHarness.Equal(1, parsed.ErrorCount);
    }),
    ("SMAPI upload accepts only canonical HTTPS log URLs", () =>
    {
        var endpoint = new Uri("https://smapi.io/log");
        TestHarness.Equal(
            "https://smapi.io/log/abc_123",
            SmapiLogUploadClient.TryResolveLogUri(endpoint, new Uri("/log/abc_123", UriKind.Relative), null)!.AbsoluteUri);
        TestHarness.Equal(
            "https://smapi.io/log/xyz-9",
            SmapiLogUploadClient.TryResolveLogUri(endpoint, null, "view https://smapi.io/log/xyz-9 now")!.AbsoluteUri);
        TestHarness.True(SmapiLogUploadClient.TryResolveLogUri(endpoint, new Uri("http://smapi.io/log/id"), null) is null);
        TestHarness.True(SmapiLogUploadClient.TryResolveLogUri(endpoint, new Uri("https://example.com/log/id"), null) is null);
        TestHarness.True(SmapiLogUploadClient.TryResolveLogUri(endpoint, new Uri("https://smapi.io/log"), null) is null);
        TestHarness.True(SmapiLogUploadClient.TryResolveLogUri(endpoint, new Uri("https://smapi.io/log/id/extra"), null) is null);
    }),
    ("SMAPI upload posts the input field and accepts a canonical redirect", () =>
    {
        using var client = new SmapiLogUploadClient(new StubHttpMessageHandler(request =>
        {
            TestHarness.Equal("https://smapi.io/log", request.RequestUri!.AbsoluteUri);
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            TestHarness.True(body.StartsWith("input=", StringComparison.Ordinal));
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("/log/synthetic_1", UriKind.Relative);
            return response;
        }));

        var result = client.UploadAsync("[12:00:00 INFO SMAPI] synthetic", CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        TestHarness.Equal("https://smapi.io/log/synthetic_1", result.AbsoluteUri);
    }),
    ("SMAPI upload rejects server errors and missing result links", () =>
    {
        using var serverError = new SmapiLogUploadClient(new StubHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.InternalServerError);
            response.Headers.Location = new Uri("/log/must_not_pass", UriKind.Relative);
            return response;
        }));
        TestHarness.Throws<HttpRequestException>(() => serverError
            .UploadAsync("[12:00:00 INFO SMAPI] synthetic", CancellationToken.None)
            .AsTask().GetAwaiter().GetResult());

        using var missingLink = new SmapiLogUploadClient(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("no result") }));
        TestHarness.Throws<HttpRequestException>(() => missingLink
            .UploadAsync("[12:00:00 INFO SMAPI] synthetic", CancellationToken.None)
            .AsTask().GetAwaiter().GetResult());
    }),
    ("Update comparison promotes an equal stable release over a dev build", () =>
    {
        TestHarness.True(GitHubUpdateService.IsNewerStableVersion("0.1.0-dev", "v0.1.0"));
        TestHarness.False(GitHubUpdateService.IsNewerStableVersion("0.1.0", "v0.1.0"));
    }),
    ("Update comparison follows semantic version order", () =>
    {
        TestHarness.True(GitHubUpdateService.IsNewerStableVersion("0.1.9", "v0.2.0"));
        TestHarness.False(GitHubUpdateService.IsNewerStableVersion("1.0.0", "v0.9.9"));
        TestHarness.Throws<InvalidDataException>(() =>
            GitHubUpdateService.IsNewerStableVersion("development", "latest"));
    }),
    ("Mod document picker requests broad access with ZIP hints", () =>
    {
        TestHarness.Equal("*/*", ModDocumentPickerPolicy.RequestMimeType);
        TestHarness.True(ModDocumentPickerPolicy.AcceptedMimeTypes.SequenceEqual(new[]
        {
            "application/zip",
            "application/x-zip-compressed",
            "application/octet-stream",
        }));
    }),
    ("Mod document picker resolves direct and multiple returned documents", () =>
    {
        TestHarness.True(ModDocumentPickerPolicy.ResolveDocuments("direct", new[] { "clip-a", "clip-b" })
            .SequenceEqual(new[] { "direct", "clip-a", "clip-b" }));
        TestHarness.True(ModDocumentPickerPolicy.ResolveDocuments<string>(null, new[] { "clip-a", null, "clip-b" })
            .SequenceEqual(new[] { "clip-a", "clip-b" }));
        TestHarness.True(ModDocumentPickerPolicy.ResolveDocuments("same", new[] { "same", "other", "same" })
            .SequenceEqual(new[] { "same", "other" }));
        TestHarness.Equal(0, ModDocumentPickerPolicy.ResolveDocuments<string>(null, Array.Empty<string>()).Count);
    }),
    ("Mod operations stay busy until initialization and translation both finish", () =>
    {
        var state = new ModOperationBusyState();
        state.SetGeneralOperation(true);
        TestHarness.True(state.IsBusy);
        state.SetTranslationOperation(true);
        state.SetGeneralOperation(false);
        TestHarness.True(state.IsBusy);
        state.SetTranslationOperation(false);
        TestHarness.False(state.IsBusy);
    }),
    ("Sha256Digest accepts canonical lowercase hex", () =>
    {
        var text = new string('a', Sha256Digest.HexLength);
        var digest = Sha256Digest.Parse(text);
        TestHarness.Equal(text, digest.Value);
        TestHarness.True(Sha256Digest.TryParse(text, out _));
    }),
    ("Sha256Digest rejects wrong length", () =>
    {
        TestHarness.False(Sha256Digest.TryParse(new string('a', 63), out _));
        TestHarness.Throws<FormatException>(() => Sha256Digest.Parse(string.Empty));
    }),
    ("Sha256Digest rejects uppercase, non-hex, and default values", () =>
    {
        TestHarness.False(Sha256Digest.TryParse(new string('A', 64), out _));
        TestHarness.False(Sha256Digest.TryParse(new string('g', 64), out _));
        TestHarness.False(default(Sha256Digest).IsValid);
    }),
    ("Signing identity canonicalizes and deduplicates current signer set", () =>
    {
        var signing = new SigningIdentity([digest3, digest1, digest3, digest2]);
        TestHarness.True(signing.CurrentSignerDigests.SequenceEqual([digest1, digest2, digest3]));
        TestHarness.Equal(0, signing.RotationHistory.Count);
    }),
    ("Signing identity preserves valid single-signer rotation order", () =>
    {
        var signing = new SigningIdentity([digest3], [digest1, digest2, digest3]);
        TestHarness.True(signing.RotationHistory.SequenceEqual([digest1, digest2, digest3]));
        TestHarness.Throws<ArgumentException>(() => new SigningIdentity([digest3], [digest1, digest1, digest3]));
        TestHarness.Throws<ArgumentException>(() => new SigningIdentity([digest3], [digest1, digest2]));
    }),
    ("Signing identity rejects history for multiple current signers", () =>
    {
        TestHarness.Throws<ArgumentException>(() => new SigningIdentity([digest1, digest2], [digest1]));
        TestHarness.Throws<ArgumentException>(() => new SigningIdentity([default(Sha256Digest)]));
        TestHarness.Throws<ArgumentException>(() => new SigningIdentity([]));
    }),
    ("Channel build limits alternate signers to installed Stardew 1.6.15.3 build 245", () =>
    {
        const string game = KnownGameCertificate.PlayPackageName;
        PackageInstallationSnapshot Snapshot(SigningIdentity? signer, string name = game, string version = "1.6.15.3", long code = 245) =>
            new(name, version, code, signer, [new PackageApkSourceSnapshot("/game/base.apk", true, null, 123, 123)], 123);
        GameCertificateVerification Verify(PackageInstallationSnapshot snapshot) =>
            KnownGameCertificate.Verify(snapshot.PackageName!, snapshot.SigningIdentity!);

        var signer = new SigningIdentity([digest1], [digest1]);
        var first = Snapshot(signer);
        var decision = Verify(first);
#if JUNIMOGATE_CHANNEL_245
        TestHarness.Equal(GameCertificateStatus.ChannelPublisherUnverified, decision.Status);
        TestHarness.True(decision.AllowsCodeExecution);
#else
        TestHarness.Equal(GameCertificateStatus.Unrecognized, decision.Status);
        TestHarness.False(decision.AllowsCodeExecution);
#endif
        TestHarness.True(decision.MatchedKnownCertificate is null);
        TestHarness.Equal(digest1, first.SigningIdentity!.CurrentSignerDigests.Single());
        TestHarness.Equal(digest1, first.SigningIdentity.RotationHistory.Single());
        TestHarness.False(KnownGameCertificate.Verify(game, signer).AllowsCodeExecution);
        TestHarness.False(Verify(Snapshot(first.SigningIdentity, code: 246)).AllowsCodeExecution);
        TestHarness.False(Verify(Snapshot(first.SigningIdentity, version: "1.6.15.4")).AllowsCodeExecution);
        TestHarness.False(Verify(Snapshot(first.SigningIdentity, name: game + "samsung")).AllowsCodeExecution);
        TestHarness.True(Snapshot(null).SigningIdentity is null);
        TestHarness.False(PackageUpdateMarker.Create(first) == PackageUpdateMarker.Create(Snapshot(new SigningIdentity([digest2]))));
        var known = Sha256Digest.Parse(KnownGameCertificate.PlayCertificateSha256);
        TestHarness.Equal(GameCertificateStatus.KnownTested, Verify(Snapshot(new SigningIdentity([known]))).Status);
        TestHarness.Equal(GameCertificateStatus.KnownTestedAfterRotation,
            Verify(Snapshot(new SigningIdentity([digest2], [known, digest2]))).Status);
    }),
    ("Known game certificate directly matches the tested Play identity", () =>
    {
        var knownDigest = Sha256Digest.Parse(KnownGameCertificate.PlayCertificateSha256);
        var verification = KnownGameCertificate.Verify(
            KnownGameCertificate.PlayPackageName,
            new SigningIdentity([knownDigest], [knownDigest]));
        TestHarness.Equal(GameCertificateStatus.KnownTested, verification.Status);
        TestHarness.True(verification.AllowsCodeExecution);
        TestHarness.Equal(knownDigest, verification.MatchedKnownCertificate!.Value);
    }),
    ("Known game certificate accepts only Android-verified single-signer rotation", () =>
    {
        var knownDigest = Sha256Digest.Parse(KnownGameCertificate.PlayCertificateSha256);
        var rotatedDigest = Sha256Digest.Parse(new string('a', 64));
        var verification = KnownGameCertificate.Verify(
            KnownGameCertificate.PlayPackageName,
            new SigningIdentity([rotatedDigest], [knownDigest, rotatedDigest]));
        TestHarness.Equal(GameCertificateStatus.KnownTestedAfterRotation, verification.Status);
        TestHarness.True(verification.AllowsCodeExecution);
        TestHarness.Equal(knownDigest, verification.MatchedKnownCertificate!.Value);
    }),
    ("Known game certificate rejects unrelated and multi-signer identities", () =>
    {
        var knownDigest = Sha256Digest.Parse(KnownGameCertificate.PlayCertificateSha256);
        var unrelatedDigest = Sha256Digest.Parse(new string('b', 64));
        var unrelated = KnownGameCertificate.Verify(
            KnownGameCertificate.PlayPackageName,
            new SigningIdentity([unrelatedDigest]));
        TestHarness.Equal(GameCertificateStatus.Unrecognized, unrelated.Status);
        TestHarness.False(unrelated.AllowsCodeExecution);
        TestHarness.True(unrelated.MatchedKnownCertificate is null);

        var multiple = KnownGameCertificate.Verify(
            KnownGameCertificate.PlayPackageName,
            new SigningIdentity([knownDigest, unrelatedDigest]));
        TestHarness.Equal(GameCertificateStatus.Unrecognized, multiple.Status);
        TestHarness.False(multiple.AllowsCodeExecution);

        var unconfigured = KnownGameCertificate.Verify(
            "com.chucklefish.stardewvalleysamsung",
            new SigningIdentity([knownDigest]));
        TestHarness.Equal(GameCertificateStatus.NotConfigured, unconfigured.Status);
        TestHarness.False(unconfigured.AllowsCodeExecution);
    }),
    ("Game installation creates a stable enriched source manifest", () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "junimogate-core-tests");
        var split = new ApkSourceIdentity(Path.Combine(root, "feature.apk"), digest2, 22, "split-2", "feature.z");
        var baseSource = new ApkSourceIdentity(Path.Combine(root, "base.apk"), digest1, 11, "base");
        var firstSplit = new ApkSourceIdentity(Path.Combine(root, "config.apk"), digest3, 33, "split-1", "config.arm64");
        var signing = new SigningIdentity([digest3], [digest1, digest3]);
        var installation = new GameInstallationIdentity(
            "com.chucklefish.stardewvalley",
            "1.6.0",
            10600,
            signing,
            "arm64-v8a",
            [split, baseSource, firstSplit]);

        TestHarness.Equal(10600L, installation.LongVersionCode);
        TestHarness.Equal("arm64-v8a", installation.SelectedAbi);
        TestHarness.True(ReferenceEquals(signing, installation.SigningIdentity));
        TestHarness.True(installation.ApkSources.Select(static source => source.Label).SequenceEqual(["base", "split-1", "split-2"]));
        TestHarness.Equal(11L, installation.ApkSources[0].Size);
        TestHarness.Equal("config.arm64", installation.ApkSources[1].SplitName);
    }),
    ("Candidate inventories canonicalize values and align to source labels", () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "junimogate-core-tests");
        var baseSource = new ApkSourceIdentity(Path.Combine(root, "base.apk"), digest1, 11, "base");
        var splitSource = new ApkSourceIdentity(Path.Combine(root, "split.apk"), digest2, 22, "split-1", "config.arm64");
        var installation = new GameInstallationIdentity(
            "com.chucklefish.stardewvalley",
            "1.6.0",
            10600,
            new SigningIdentity([digest1]),
            "arm64-v8a",
            [splitSource, baseSource]);
        var splitInventory = new ApkSourceInventory(
            "split-1",
            [ApkSourceRoleNames.ModernAssemblyBlob],
            ["ARM64-V8A", "arm64-v8a"],
            ["ARM64-V8A"]);
        var baseInventory = new ApkSourceInventory(
            "base",
            [ApkSourceRoleNames.GameContent],
            [],
            []);
        var candidate = new GameInstallationCandidate(installation, [splitInventory, baseInventory]);

        TestHarness.True(candidate.SourceInventories.Select(static inventory => inventory.SourceLabel).SequenceEqual(["base", "split-1"]));
        TestHarness.True(candidate.SourceInventories[1].NativeAbis.SequenceEqual(["arm64-v8a"]));
        TestHarness.Throws<ArgumentException>(() => new GameInstallationCandidate(installation, [baseInventory]));
        TestHarness.Throws<ArgumentException>(() => new ApkSourceInventory("base", [""], [], []));
    }),
    ("Package update marker is stable and changes with package source metadata", () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "junimogate-core-tests");
        var signing = new SigningIdentity([digest1]);
        var first = new PackageInstallationSnapshot(
            "com.chucklefish.stardewvalley",
            "1.6.15.3",
            245,
            signing,
            [
                new PackageApkSourceSnapshot(Path.Combine(root, "base.apk"), true, null, 100, 1_000),
                new PackageApkSourceSnapshot(Path.Combine(root, "split.apk"), false, "config.arm64_v8a", 200, 2_000),
            ],
            lastUpdateTimeUtcMilliseconds: 3_000);
        var reordered = new PackageInstallationSnapshot(
            first.PackageName,
            first.VersionName,
            first.LongVersionCode,
            signing,
            first.ApkSources.Reverse(),
            first.LastUpdateTimeUtcMilliseconds);
        var updated = new PackageInstallationSnapshot(
            first.PackageName,
            first.VersionName,
            first.LongVersionCode,
            signing,
            [
                first.ApkSources[0],
                first.ApkSources[1] with { LastModifiedTimeUtcMilliseconds = 2_001 },
            ],
            first.LastUpdateTimeUtcMilliseconds);

        var marker = PackageUpdateMarker.Create(first);
        TestHarness.Equal(64, marker.Length);
        TestHarness.Equal(marker, PackageUpdateMarker.Create(reordered));
        TestHarness.False(marker.Equals(PackageUpdateMarker.Create(updated), StringComparison.Ordinal));
        TestHarness.Throws<InvalidDataException>(() => PackageUpdateMarker.Create(new PackageInstallationSnapshot(
            first.PackageName,
            first.VersionName,
            first.LongVersionCode,
            signing,
            [new PackageApkSourceSnapshot(Path.Combine(root, "base.apk"), true, null)])));
    }),
    ("APK source and installation reject ambiguous identities", () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "junimogate-core-tests");
        var baseSource = new ApkSourceIdentity(Path.Combine(root, "base.apk"), digest1, 11, "base");
        var signing = new SigningIdentity([digest1]);
        TestHarness.Throws<ArgumentException>(() => new ApkSourceIdentity(Path.Combine(root, "invalid.apk"), default, 0, "base"));
        TestHarness.Throws<ArgumentOutOfRangeException>(() => new ApkSourceIdentity(Path.Combine(root, "invalid.apk"), digest1, -1, "base"));
        TestHarness.Throws<ArgumentException>(() => new ApkSourceIdentity(Path.Combine(root, "invalid.apk"), digest1, 0, "split-0", "bad"));
        TestHarness.Throws<ArgumentException>(() => new ApkSourceIdentity(Path.Combine(root, "invalid.apk"), digest1, 0, "base", "not-base"));
        TestHarness.Throws<ArgumentException>(() => new GameInstallationIdentity(
            "invalid",
            "1.6.0",
            1,
            signing,
            "arm64-v8a",
            [baseSource]));
        TestHarness.Throws<ArgumentException>(() => new GameInstallationIdentity(
            "com.chucklefish.stardewvalley",
            "1.6.0",
            1,
            signing,
            "arm64-v8a",
            [new ApkSourceIdentity(Path.Combine(root, "split.apk"), digest2, 1, "split-1", "feature")]));
    }),
    ("Prepared runtime inventory resolves valid files once", () =>
    {
        using var fixture = new RuntimeInventoryFixture();
        var assembly = fixture.Write("assemblies/Game.dll", [1, 2, 3]);
        var content = fixture.Write("Content/Maps/Farm.xnb", [4, 5, 6, 7]);

        var assemblies = PreparedRuntimeFileInventoryBuilder.BuildAndValidate(
            fixture.Root,
            [new PreparedRuntimeFileSpec("Game", "assemblies/Game.dll", assembly)],
            StringComparer.OrdinalIgnoreCase,
            "managed assembly");
        var contentFiles = PreparedRuntimeFileInventoryBuilder.BuildAndValidate(
            fixture.Root,
            [new PreparedRuntimeFileSpec("Content/Maps/Farm.xnb", "Content/Maps/Farm.xnb", content)],
            StringComparer.Ordinal,
            "Content",
            "Content/");

        TestHarness.Equal(Path.Combine(fixture.Root, "assemblies", "Game.dll"), assemblies["game"]);
        TestHarness.Equal(Path.Combine(fixture.Root, "Content", "Maps", "Farm.xnb"), contentFiles["Content/Maps/Farm.xnb"]);
    }),
    ("Prepared runtime inventory rejects missing and changed files", () =>
    {
        using var fixture = new RuntimeInventoryFixture();
        fixture.Write("assemblies/Game.dll", [1, 2, 3]);
        TestHarness.Throws<FileNotFoundException>(() => PreparedRuntimeFileInventoryBuilder.BuildAndValidate(
            fixture.Root,
            [new PreparedRuntimeFileSpec("Missing", "assemblies/Missing.dll", 1)],
            StringComparer.OrdinalIgnoreCase,
            "managed assembly"));
        TestHarness.Throws<InvalidDataException>(() => PreparedRuntimeFileInventoryBuilder.BuildAndValidate(
            fixture.Root,
            [new PreparedRuntimeFileSpec("Game", "assemblies/Game.dll", 4)],
            StringComparer.OrdinalIgnoreCase,
            "managed assembly"));
    }),
    ("Prepared runtime inventory rejects duplicate identities and Content paths", () =>
    {
        using var fixture = new RuntimeInventoryFixture();
        var first = fixture.Write("assemblies/First.dll", [1]);
        var second = fixture.Write("assemblies/Second.dll", [2]);
        TestHarness.Throws<InvalidDataException>(() => PreparedRuntimeFileInventoryBuilder.BuildAndValidate(
            fixture.Root,
            [
                new PreparedRuntimeFileSpec("Game", "assemblies/First.dll", first),
                new PreparedRuntimeFileSpec("game", "assemblies/Second.dll", second),
            ],
            StringComparer.OrdinalIgnoreCase,
            "managed assembly"));

        var content = fixture.Write("Content/Test.xnb", [3]);
        TestHarness.Throws<InvalidDataException>(() => PreparedRuntimeFileInventoryBuilder.BuildAndValidate(
            fixture.Root,
            [
                new PreparedRuntimeFileSpec("Content/Test.xnb", "Content/Test.xnb", content),
                new PreparedRuntimeFileSpec("Content/Test.xnb", "Content/Test.xnb", content),
            ],
            StringComparer.Ordinal,
            "Content",
            "Content/"));
    }),
    ("Prepared runtime inventory rejects escaping and noncanonical paths", () =>
    {
        using var fixture = new RuntimeInventoryFixture();
        foreach (var path in new[] { "../escape.dll", "/absolute.dll", "assemblies\\Game.dll", "Content//Test.xnb" })
        {
            TestHarness.Throws<InvalidDataException>(() => PreparedRuntimeFileInventoryBuilder.BuildAndValidate(
                fixture.Root,
                [new PreparedRuntimeFileSpec("Game", path, 1)],
                StringComparer.OrdinalIgnoreCase,
                "managed assembly"));
        }
    }),
    ("Product diagnostics read only a bounded log tail", () =>
        ProductDiagnosticTests.ReadsOnlyTheBoundedTail()),
    ("Product diagnostics redact private paths and tokens", () =>
        ProductDiagnosticTests.RedactsPrivatePathsAndTokens()),
    ("Product diagnostics create a path-free bounded ZIP", () =>
        ProductDiagnosticTests.CreatesAPathFreeBoundedZip()),
    ("Save backup catalog lists only complete ZIP files", () =>
        SaveBackupCatalogTests.ListsOnlyCompleteTopLevelZipBackups()),
    ("Save backup catalog exports one exact backup", () =>
        SaveBackupCatalogTests.ExportsOneExactBackup()),
    ("Save backup catalog rejects traversal and incomplete files", () =>
        SaveBackupCatalogTests.RejectsTraversalAndIncompleteSelections()),
    ("Live save catalog reads user metadata without nested name confusion", () =>
        SaveGameManagementTests.ReadsLiveSaveMetadataWithoutNestedNameConfusion()),
    ("Save archive inspector finds nested and root save packages", () =>
        SaveGameManagementTests.FindsNestedAndRootSaveArchives()),
    ("Save import protects replacements with a safety backup", () =>
        SaveGameManagementTests.ImportsNewSavesAndProtectsReplacements()),
    ("Save import rejects traversal and preserves Mod sidecars", () =>
        SaveGameManagementTests.RejectsTraversalAndPreservesSidecarFiles()));

sealed class RuntimeInventoryFixture : IDisposable
{
    public RuntimeInventoryFixture()
    {
        Root = Path.Combine(Path.GetTempPath(), $"junimogate-runtime-inventory-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public long Write(string relativePath, byte[] bytes)
    {
        var path = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return bytes.LongLength;
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}

sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) => Task.FromResult(response(request));
}
