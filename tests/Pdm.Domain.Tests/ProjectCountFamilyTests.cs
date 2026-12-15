using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProjectCountFamilyTests
{
    private static readonly Guid FamilyId = Guid.NewGuid();
    private static readonly Guid Project = Guid.NewGuid();
    private static readonly Guid Model = Guid.NewGuid();
    private static readonly Guid Drawing = Guid.NewGuid();
    private const string Scope = "local/pdm/公司甲";
    private const string FileName = "夹具 '底板' <1> 😀.SLDPRT";

    private static ProjectCountFamily Create(Guid? project = null, Guid? model = null, string file = FileName,
        string kind = nameof(DocumentKind.Part), Guid? related = null, Guid? drawing = null)
    {
        var family = new ProjectCountFamily();
        family.Documents.Add(new() { FamilyId = FamilyId, ProjectId = project ?? Project, Id = model ?? Model,
            FileName = file, Kind = kind });
        family.Documents.Add(new() { FamilyId = FamilyId, ProjectId = Project, Id = Drawing,
            FileName = "配套工程图.SLDDRW", Kind = nameof(DocumentKind.Drawing) });
        family.Relations.Add(new() { FamilyId = FamilyId, ModelDocumentId = related ?? Model, DrawingDocumentId = drawing ?? Drawing });
        return family;
    }

    [Fact]
    public void CanonicalFingerprintIsIdenticalToV1EvenWhenQueryOrderChanges()
    {
        var original = Create();
        var documents = original.Documents.Select(row => new ProjectReferenceDocumentCounts.Document(row.Id,
            row.ProjectId, row.FileName, Enum.Parse<DocumentKind>(row.Kind))).OrderBy(d => d.Id).ToArray();
        var relations = new DocumentModelDrawingRelation[] { new(Model, Drawing) };
        var old = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { Documents = documents, Relations = relations })));
        using var cache = new ProjectCountFingerprintCache();
        var first = cache.Resolve(original, Scope, FamilyId, null, default, out var reused);
        Assert.False(reused);
        Assert.Equal(old, first.Canonical);
        var reverse = Create();
        reverse.Documents.Reverse();
        var changed = cache.Resolve(reverse, Scope, FamilyId, null, default, out reused);
        Assert.False(reused);
        Assert.NotEqual(first.Input, changed.Input);
        Assert.Equal(old, changed.Canonical);
        Assert.Equal(first, cache.Resolve(Create(), Scope, FamilyId, null, default, out reused));
        Assert.True(reused);
    }

    [Fact]
    public void SameRowCountCannotHideChangesToIdentityKindNameOrDrawingPair()
    {
        using var cache = new ProjectCountFingerprintCache();
        var first = cache.Resolve(Create(), Scope, FamilyId, null, default, out _);
        foreach (var sample in new[] { Create(project: Guid.NewGuid()), Create(model: Guid.NewGuid()),
            Create(file: FileName.ToLowerInvariant()), Create(file: FileName + " "), Create(kind: nameof(DocumentKind.Drawing)),
            Create(related: Guid.NewGuid()), Create(drawing: Guid.NewGuid()) })
        {
            var result = cache.Resolve(sample, Scope, FamilyId, null, default, out var hit);
            Assert.False(hit);
            Assert.NotEqual(first.Input, result.Input);
            Assert.NotEqual(first.Canonical, result.Canonical);
        }
        var withoutPair = Create();
        withoutPair.Relations.Clear();
        Assert.NotEqual(first.Canonical, cache.Resolve(withoutPair, Scope, FamilyId, null, default, out _).Canonical);
        Assert.NotEqual(first.Input, Create().InputDigest("local/pdm/公司乙", FamilyId, default));
        Assert.NotEqual(first.Input, Create().InputDigest(Scope, Guid.NewGuid(), default));
        Assert.NotEqual(Create(file: "ab", kind: "c").InputDigest(Scope, FamilyId, default),
            Create(file: "a", kind: "bc").InputDigest(Scope, FamilyId, default));
        Assert.Throws<OperationCanceledException>(() => cache.Resolve(Create(), Scope, FamilyId, null,
            new CancellationToken(true), out _));
    }

    [Fact]
    public async Task CheckpointKeepsLegacyCountKeysAndAuthenticatesFingerprintBeforeReuse()
    {
        var directory = Directory.CreateTempSubdirectory("plm-fingerprint-");
        var provider = new EphemeralDataProtectionProvider();
        ProjectCountCheckpoint Open(string scope = Scope) => new(directory.FullName, scope, provider, null);
        try
        {
            var family = Create();
            var key = ProjectCountCheckpoint.Digest("当前快照/" + family.CanonicalDigest());
            var counts = new ProjectCountCheckpoint.Counts(2, 1, 1);
            await Open().SaveAsync(new() { [key] = counts }, default);
            var legacy = Open();
            using var cache = new ProjectCountFingerprintCache();
            var verified = cache.Resolve(family, Scope, FamilyId, legacy, default, out var reused);
            Assert.False(reused);
            Assert.True(legacy.TryGet(key, out var previous));
            Assert.Equal(counts, previous);
            await legacy.SaveAsync(new() { [key] = counts with { Family = verified } }, default);
            using var restarted = new ProjectCountFingerprintCache();
            var next = Open();
            Assert.Equal(verified, restarted.Resolve(Create(), Scope, FamilyId, next, default, out reused));
            Assert.True(reused);
            Assert.True(next.TryGet(key, out var restored));
            Assert.Equal(2, restored.All);
            Assert.False(next.TryGet(ProjectCountCheckpoint.Digest("新快照/" + verified.Canonical), out _));
            Assert.Null(Open("公司乙").FindFingerprint(verified.Input));
            Assert.NotEqual(verified, restarted.Resolve(Create(file: "更名"), Scope, FamilyId, next, default, out reused));
            Assert.False(reused);
            var file = Assert.Single(directory.GetFiles());
            var bytes = await File.ReadAllBytesAsync(file.FullName);
            bytes[^1] ^= 1;
            await File.WriteAllBytesAsync(file.FullName, bytes);
            using var clean = new ProjectCountFingerprintCache();
            Assert.Equal(verified, clean.Resolve(Create(), Scope, FamilyId, Open(), default, out reused));
            Assert.False(reused);
        }
        finally
        {
            foreach (var file in directory.GetFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public async Task ConcurrentFirstReadsShareCanonicalWorkForTheSameInput()
    {
        using var cache = new ProjectCountFingerprintCache();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readers = Enumerable.Range(0, 16).Select(async _ =>
        {
            var family = Create();
            for (var i = 0; i < 1000; i++) family.Relations.Add(new() { ModelDocumentId = Model, DrawingDocumentId = Drawing });
            await start.Task;
            var digest = cache.Resolve(family, Scope, FamilyId, null, default, out var reused);
            return (digest, reused);
        }).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(readers);
        Assert.Single(results, r => !r.reused);
        Assert.Single(results.Select(r => r.digest).Distinct());
    }

    [Fact]
    public void MultiBlockInputsIncludeLastRowAndEmptyFamilyIsDeterministic()
    {
        var family = new ProjectCountFamily();
        var empty = family.InputDigest(Scope, FamilyId, default);
        Assert.Equal(empty, new ProjectCountFamily().InputDigest(Scope, FamilyId, default));
        for (var i = 0; i < 2200; i++)
        {
            family.Documents.Add(new() { Id = Guid.NewGuid(), ProjectId = Project, FileName = FileName, Kind = "Part" });
            family.Relations.Add(new() { ModelDocumentId = Model, DrawingDocumentId = Guid.NewGuid() });
        }
        var before = family.InputDigest(Scope, FamilyId, default);
        Assert.NotEqual(empty, before);
        family.Relations[^1] = new() { ModelDocumentId = Model, DrawingDocumentId = Drawing };
        Assert.NotEqual(before, family.InputDigest(Scope, FamilyId, default));
    }
}
