using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;
using Upton.Pdm.Domain;

namespace Pdm.Domain.Tests;

public sealed class ArchiveUploadStorageTests
{
    [Fact]
    public async Task ParallelArchiveUploadSessionsPublishCompleteMetadataAfterRegistration()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdm-archive-upload-registration", Guid.NewGuid().ToString("N"));
        try
        {
            var clock = TimeProvider.System;
            var repository = new InMemoryPdmRepository(clock);
            var project = await repository.CreateProjectAsync(new("QA-UPLOAD-REG", "并行上传会话验收", "admin",
                Path.Combine(root, "vault"), Path.Combine(root, "release")), "admin", default);
            var checkoutSession = Guid.NewGuid();
            var documents = new[]
            {
                await Upton.Pdm.Domain.Tests.ArchiveBatchTests.Register(repository, project, "QA-REG-A", DocumentKind.Part, checkoutSession),
                await Upton.Pdm.Domain.Tests.ArchiveBatchTests.Register(repository, project, "QA-REG-B", DocumentKind.Part, checkoutSession)
            };
            var options = new PdmStorageOptions { UploadTempRoot = Path.Combine(root, "uploads") };
            var proxy = DispatchProxy.Create<IPdmRepository, ArchiveUploadRegistrationProbe>();
            var probe = (ArchiveUploadRegistrationProbe)proxy;
            probe.Target = repository;
            probe.StorageOptions = options;
            var storage = new LocalFileStorage(Options.Create(options), proxy, clock);
            var batchId = Guid.NewGuid();
            var bytes = "archive-session"u8.ToArray();
            var sha256 = Convert.ToHexString(SHA256.HashData(bytes));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            var sessions = await Task.WhenAll(documents.Select(document => storage.StartArchiveUploadAsync(
                project.Id, document.FileName, bytes.Length, sha256, "admin",
                new ArchiveUploadContext(batchId, document.Id, checkoutSession), timeout.Token)));

            Assert.NotEqual(sessions[0].Id, sessions[1].Id);
            for (var i = 0; i < sessions.Length; i++)
            {
                var session = sessions[i];
                var document = documents[i];
                var published = await storage.GetUploadSessionAsync(session.Id, timeout.Token);
                Assert.Equal(session, published);
                Assert.Equal(project.Id, published.ProjectId);
                Assert.Equal(new ArchiveUploadContext(batchId, document.Id, checkoutSession), published.ArchiveContext);
                Assert.Equal(Path.Combine(".versions", document.Id.ToString("N"), session.Id.ToString("N"), document.FileName),
                    published.TargetRelativePath);
                Assert.Equal("admin", published.Owner);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    public class ArchiveUploadRegistrationProbe : DispatchProxy
    {
        private readonly TaskCompletionSource registrationsInFlight = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int registrations;
        public IPdmRepository Target { get; set; } = null!;
        public PdmStorageOptions StorageOptions { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IPdmRepository.RegisterArchiveUploadAsync))
                return RegisterAsync((UploadSession)args![0]!, (CancellationToken)args[1]!);
            return method.Invoke(Target, args);
        }

        private async Task RegisterAsync(UploadSession session, CancellationToken cancellationToken)
        {
            var metadata = StorageOptions.UploadPath(Path.Combine(session.Id.ToString("N"), "session.json"));
            Assert.False(File.Exists(metadata), "登记归档身份前不得公开上传会话元数据。");
            await Target.RegisterArchiveUploadAsync(session, cancellationToken);
            if (Interlocked.Increment(ref registrations) == 2) registrationsInFlight.SetResult();
            // Hold both repository calls open so the two storage operations must overlap.
            await registrationsInFlight.Task.WaitAsync(cancellationToken);
            Assert.False(File.Exists(metadata), "归档会话登记返回前不得公开上传会话元数据。");
        }
    }

    [Fact]
    public async Task ExpiredOwnedStagingIsCollectedButAdoptedAndLegacyFilesRemain()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdm-owned-upload", Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new UploadClock();
            var repository = new InMemoryPdmRepository(clock);
            var project = await repository.CreateProjectAsync(new("QA-OWNED", "归属回收验收", "admin", Path.Combine(root,"vault"), Path.Combine(root,"release")), "admin", default);
            var storage = new LocalFileStorage(Options.Create(new PdmStorageOptions { UploadTempRoot = Path.Combine(root,"uploads"), ChunkSizeBytes = 4 }), repository, clock);
            var bytes = "123456"u8.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            var editSession = Guid.NewGuid();
            async Task<(PdmDocument Document, UploadSession Upload, StoredFile File)> Upload(string name)
            {
                var document = await Upton.Pdm.Domain.Tests.ArchiveBatchTests.Register(repository, project, name, DocumentKind.Part, editSession);
                var upload = await storage.StartArchiveUploadAsync(project.Id, document.FileName, bytes.Length, hash, "admin", new(Guid.NewGuid(),document.Id,editSession), default);
                await storage.WriteChunkAsync(upload.Id,0,new MemoryStream(bytes[..4]),default);
                await storage.WriteChunkAsync(upload.Id,1,new MemoryStream(bytes[4..]),default);
                await Assert.ThrowsAsync<PdmConflictException>(() => storage.CompleteUploadAsync(upload.Id,".versions/wrong",default));
                return (document,upload,await storage.CompleteUploadAsync(upload.Id,upload.TargetRelativePath!,default));
            }
            var adopted = await Upload("ADOPTED");
            var unused = await Upload("UNUSED");
            var adoptedCommit = Upton.Pdm.Domain.Tests.ArchiveBatchTests.Commit(project,adopted.Document,Upton.Pdm.Domain.Tests.ArchiveBatchTests.Node(adopted.Document),'A') with { File=adopted.File };
            await repository.CheckInBatchVersionsAsync(adopted.Upload.ArchiveContext!.BatchId,"accepted","admin",editSession,[new(adopted.Document.Id,adoptedCommit)],default);
            var legacy = await storage.StartUploadAsync(project.Id,"legacy.SLDPRT",bytes.Length,hash,default,"admin");
            await storage.WriteChunkAsync(legacy.Id,0,new MemoryStream(bytes[..4]),default);
            await storage.WriteChunkAsync(legacy.Id,1,new MemoryStream(bytes[4..]),default);
            var legacyFile = await storage.CompleteUploadAsync(legacy.Id,".versions/legacy/file.SLDPRT",default);
            clock.Now = clock.Now.AddDays(2);
            await storage.CleanupExpiredArchiveUploadsAsync(default);
            Assert.False(File.Exists(Path.Combine(project.VaultLocation,unused.File.RelativePath)));
            Assert.True(File.Exists(Path.Combine(project.VaultLocation,adopted.File.RelativePath)));
            Assert.True(File.Exists(Path.Combine(project.VaultLocation,legacyFile.RelativePath)));
            var staleCommit = Upton.Pdm.Domain.Tests.ArchiveBatchTests.Commit(project,unused.Document,Upton.Pdm.Domain.Tests.ArchiveBatchTests.Node(unused.Document),'A') with { File=unused.File };
            await Assert.ThrowsAsync<PdmConflictException>(() => repository.CheckInBatchVersionsAsync(unused.Upload.ArchiveContext!.BatchId,"stale","admin",editSession,[new(unused.Document.Id,staleCommit)],default));
            await storage.CleanupExpiredArchiveUploadsAsync(default);
            Assert.Empty(await repository.ClaimExpiredArchiveUploadsAsync(50,default));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                foreach (var file in Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories)) File.SetAttributes(file,FileAttributes.Normal);
                Directory.Delete(root,true);
            }
        }
    }

    private sealed class UploadClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumeAndCompletionReplayRetainOneImmutableFile(bool interrupted)
    {
        var root = Path.Combine(Path.GetTempPath(), "pdm-archive-upload", Guid.NewGuid().ToString("N"));
        try
        {
            var repository = new InMemoryPdmRepository(TimeProvider.System);
            var project = await repository.CreateProjectAsync(new CreateProjectCommand("QA-UPLOAD", "续传验收", "admin", Path.Combine(root, "vault"), Path.Combine(root, "release")), "admin", default);
            var storage = new LocalFileStorage(Options.Create(new PdmStorageOptions { UploadTempRoot = Path.Combine(root, "uploads"), ChunkSizeBytes = 4 }), repository, TimeProvider.System);
            var bytes = "1234567890"u8.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            var session = await storage.StartUploadAsync(project.Id, "QA.SLDPRT", bytes.Length, hash, default, "admin");
            await storage.WriteChunkAsync(session.Id, 0, new MemoryStream(bytes[..4]), default);
            if (interrupted)
            {
                Assert.Equal(4, (await storage.GetUploadSessionAsync(session.Id, default)).ReceivedLength);
                await Assert.ThrowsAsync<PdmConflictException>(() => storage.CompleteUploadAsync(session.Id, ".versions/qa/file.SLDPRT", default));
                storage = new LocalFileStorage(Options.Create(new PdmStorageOptions { UploadTempRoot = Path.Combine(root, "uploads"), ChunkSizeBytes = 4 }), repository, TimeProvider.System);
            }
            await storage.WriteChunkAsync(session.Id, 1, new MemoryStream(bytes[4..8]), default);
            await storage.WriteChunkAsync(session.Id, 2, new MemoryStream(bytes[8..]), default);
            var first = await storage.CompleteUploadAsync(session.Id, ".versions/qa/file.SLDPRT", default);
            var replay = await storage.CompleteUploadAsync(session.Id, first.RelativePath, default);
            Assert.Equal(first, replay);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(project.VaultLocation, first.RelativePath)));
            Assert.True(File.GetAttributes(Path.Combine(project.VaultLocation, first.RelativePath)).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal(bytes.Length, (await storage.GetUploadSessionAsync(session.Id, default)).ReceivedLength);
            await Assert.ThrowsAsync<PdmConflictException>(() => storage.CompleteUploadAsync(session.Id, ".versions/other/file.SLDPRT", default));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(root, true);
            }
        }
    }
}
