using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

internal static partial class Program
{
    static async Task ControlledWorkspaceStorageScenario(string output)
    {
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        TreeCallStatic("PdmDocumentIdentityStore", "ConfigureBrowserReadScope", output);
        var bytes = System.Text.Encoding.UTF8.GetBytes("verified stored bytes");
        var temporary = Path.Combine(output, ".pstorage");
        var target = Path.Combine(output, "TEST.SLDPRT");
        using var client = (IDisposable)New("PdmApiClient", "http://download.invalid/");
        var file = New("ControlledOpenFileDto");
        Set(file, "DocumentId", Guid.NewGuid());
        Set(file, "VersionId", Guid.NewGuid());
        Set(file, "FileName", "TEST.SLDPRT");
        Set(file, "FileLength", (long)bytes.Length);
        File.WriteAllBytes(temporary, bytes);
        var hash = WorkingReuseHash(temporary);
        Set(file, "Sha256", hash);
        var damaged = (byte[])bytes.Clone();
        damaged[0] ^= 1;
        File.WriteAllBytes(temporary, damaged);
        Task<bool> Promote() => (Task<bool>)TreeCall(client, "TryPublishVerifiedWorkspaceReadViewAsync", file, temporary,
            target, (long)bytes.Length, hash, CancellationToken.None);
        if (await Promote() || !File.Exists(temporary) || File.Exists(target))
            throw new Exception("独立校验不得接受同长损坏的暂存文件。");
        File.WriteAllBytes(temporary, bytes);
        if (!await Promote() || File.Exists(temporary) || WorkingReuseHash(target) != hash
            || !(bool)TreeCallStatic("ControlledReferenceMaterializer", "Matches", target, file))
            throw new Exception("独立校验须核对实盘内容，并在同一文件完成就位后登记原版本。");
        Console.WriteLine("PASS: independent storage verification rejects same-length corruption and binds the verified file");
    }

    static async Task ControlledDownloadRetryScenario(string output)
    {
        output = Path.GetFullPath(output);
        var reference = Path.Combine(output, "reference");
        Directory.CreateDirectory(reference);
        var source = Path.Combine(reference, "TEST.SLDASM");
        var bytes = System.Text.Encoding.UTF8.GetBytes("verified assembly bytes");
        File.WriteAllBytes(source, bytes);
        var expectedHash = WorkingReuseHash(source);
        var shortBody = bytes.Take(5).ToArray();
        var wrongHashBody = (byte[])bytes.Clone();
        wrongHashBody[0] ^= 1;
        foreach (var mode in new[] { "timeout-then-success", "503-then-success", "short-then-success",
            "wrong-hash-then-success", "body-io-then-success", "exhausted", "forbidden", "invalid-hash",
            "local-data-changed", "caller-cancels", "caller-cancels-during-body" })
        {
            var file = New("ControlledOpenFileDto");
            var documentId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            Set(file, "DocumentId", documentId);
            Set(file, "VersionId", versionId);
            Set(file, "FileName", "TEST.SLDASM");
            Set(file, "Sha256", expectedHash);
            Set(file, "FileLength", (long)bytes.Length);
            var path = Path.Combine(output, mode);
            var target = Path.Combine(path, "TEST.SLDASM");
            var requestPath = "/api/documents/" + documentId + "/versions/" + versionId + "/file";
            string[] OutputFiles() => Directory.Exists(path)
                ? Directory.GetFiles(path, "*", SearchOption.AllDirectories) : Array.Empty<string>();
            var calls = 0;
            ControlledInterruptedBody interruptedBody = null;
            using (var token = new CancellationTokenSource())
            using (var client = (IDisposable)New("PdmApiClient", "http://download.invalid/"))
            using (var handler = new ReferenceRecoveryHandler(request =>
            {
                calls++;
                if (request.Method != HttpMethod.Get || request.RequestUri.AbsolutePath != requestPath)
                    throw new Exception("受控下载每次尝试均须使用同一图档和固定版本。");
                if (OutputFiles().Length != 0)
                    throw new Exception("重新请求前仍有上次尝试留下的临时文件或提前发布的图档。");
                if (mode == "caller-cancels") { token.Cancel(); throw new TaskCanceledException(); }
                if (mode == "timeout-then-success" && calls == 1) throw new TaskCanceledException();
                if (mode == "exhausted" || mode == "503-then-success" && calls == 1)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (mode == "forbidden") return new HttpResponseMessage(HttpStatusCode.Forbidden);
                HttpContent body;
                if (mode == "short-then-success" && calls == 1)
                {
                    body = new ByteArrayContent(shortBody);
                    body.Headers.ContentLength = bytes.Length;
                }
                else if (mode == "invalid-hash" || mode == "wrong-hash-then-success" && calls == 1)
                    body = new ByteArrayContent(wrongHashBody);
                else if (mode == "local-data-changed")
                    body = new StreamContent(new ControlledPostWriteChange(bytes, () => File.WriteAllBytes(OutputFiles().Single(), wrongHashBody)));
                else if (calls == 1 && (mode == "body-io-then-success" || mode == "caller-cancels-during-body"))
                {
                    interruptedBody = new ControlledInterruptedBody(shortBody, mode == "caller-cancels-during-body" ? token : null);
                    body = new StreamContent(interruptedBody);
                    body.Headers.ContentLength = bytes.Length;
                }
                else
                    body = new ByteArrayContent(bytes);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = body };
            }))
            using (var http = new HttpClient(handler) { BaseAddress = new Uri("http://download.invalid/") })
            {
                SetField(client, "controlledOpenHttpClient", http);
                Exception failure = null;
                try { await (Task)TreeCall(client, "DownloadControlledOpenFileAsync", file, path, token.Token); }
                catch (Exception error) { failure = error; }
                var success = mode.EndsWith("-then-success", StringComparison.Ordinal);
                var expectedCalls = success || mode == "local-data-changed" ? 2 : mode == "exhausted" || mode == "invalid-hash" ? 3 : 1;
                var expectedFiles = success ? new[] { target } : Array.Empty<string>();
                if ((failure == null) != success || calls != expectedCalls
                    || !OutputFiles().SequenceEqual(expectedFiles, StringComparer.OrdinalIgnoreCase)
                    || success && WorkingReuseHash(target) != expectedHash)
                    throw new Exception("下载重试、完整性核对或临时文件清理结果错误：" + mode, failure);
                if (mode == "exhausted")
                {
                    var message = (string)Type("PdmAddin").GetMethod("OpenDocumentErrorMessage", Flags).Invoke(null, new object[] { failure });
                    if (!message.Contains("TEST.SLDASM") || !message.Contains("PLM服务暂不可用") || message.Contains("插件已加载"))
                        throw new Exception("下载失败提示没有指出图档及PLM服务原因。");
                }
                if (mode == "invalid-hash" && !(failure.GetBaseException() is InvalidDataException))
                    throw new Exception("多次等长坏哈希应保持完整性失败，禁止发布工作文件。", failure);
                if (mode == "local-data-changed" && (!(failure is InvalidOperationException)
                    || !failure.Message.Contains("本机写入后读回的内容发生变化")))
                    throw new Exception("接收的内容正确但落盘内容发生变化时，应定位本机完整性失败。", failure);
                if (mode.StartsWith("caller-cancels", StringComparison.Ordinal) && !(failure is OperationCanceledException))
                    throw new Exception("主动取消应直接结束下载。", failure);
                if ((mode == "body-io-then-success" || mode == "caller-cancels-during-body")
                    && (interruptedBody == null || !interruptedBody.DeliveredPrefix || !interruptedBody.Interrupted))
                    throw new Exception("测试必须实际经过已收到一段字节后的响应流中断。", failure);
                Console.WriteLine("PASS: controlled download " + mode);
            }
        }
    }

    private sealed class ControlledPostWriteChange : MemoryStream
    {
        private Action change;

        internal ControlledPostWriteChange(byte[] bytes, Action change) : base(bytes, writable: false)
        {
            this.change = change;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Interlocked.Exchange(ref change, null)?.Invoke();
            base.Dispose(disposing);
        }
    }

    private sealed class ControlledInterruptedBody : Stream
    {
        private readonly byte[] prefix;
        private readonly CancellationTokenSource cancellation;
        internal bool DeliveredPrefix { get; private set; }
        internal bool Interrupted { get; private set; }

        internal ControlledInterruptedBody(byte[] prefix, CancellationTokenSource cancellation)
        {
            this.prefix = prefix;
            this.cancellation = cancellation;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0) return 0;
            if (DeliveredPrefix)
            {
                Interrupted = true;
                if (cancellation != null)
                {
                    cancellation.Cancel();
                    cancellation.Token.ThrowIfCancellationRequested();
                }
                throw new IOException("响应体在读取部分字节后中断。");
            }
            var length = Math.Min(count, prefix.Length);
            Array.Copy(prefix, 0, buffer, offset, length);
            DeliveredPrefix = true;
            return length;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            if (token.IsCancellationRequested) return Task.FromCanceled<int>(token);
            try { return Task.FromResult(Read(buffer, offset, count)); }
            catch (OperationCanceledException error) { return Task.FromCanceled<int>(error.CancellationToken); }
            catch (IOException error) { return Task.FromException<int>(error); }
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
