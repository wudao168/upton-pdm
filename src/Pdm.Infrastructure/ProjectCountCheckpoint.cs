using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace Upton.Pdm.Infrastructure;

// 可丢弃的启动缓存。只保存经过认证保护的输入摘要和三项计数；不保存项目、引用、文件名或任何授权。
internal sealed class ProjectCountCheckpoint
{
    internal sealed record Fingerprint(string Input, string Canonical);
    internal readonly record struct Counts(int All, int Model, int Drawing)
    {
        // 同一保护文件中每个家族只附带一对摘要。旧版可忽略该属性，旧文件缺少时重新核验。
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Fingerprint? Family { get; init; }
    }
    private readonly string file;
    private readonly IDataProtector protector;
    private readonly ILogger? logger;
    private readonly Lazy<Dictionary<string, Counts>> saved;
    private readonly Lazy<Dictionary<string, Fingerprint>> fingerprints;

    internal ProjectCountCheckpoint(string directory, string scope, IDataProtectionProvider protection, ILogger? logger)
    {
        var id = Digest(scope);
        file = Path.Combine(directory, id + ".counts");
        protector = protection.CreateProtector("UPLM.ProjectReferenceCounts.v1." + id);
        this.logger = logger;
        saved = new(Read);
        fingerprints = new(() =>
        {
            var result = new Dictionary<string, Fingerprint>();
            foreach (var counts in saved.Value.Values)
                if (counts.Family is { Input.Length: 64, Canonical.Length: 64 } family)
                    result.TryAdd(family.Input, family);
            return result;
        });
    }

    internal static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal Fingerprint? FindFingerprint(string input) => fingerprints.Value.GetValueOrDefault(input);

    internal bool TryGet(string key, out Counts counts) => saved.Value.TryGetValue(key, out counts)
        && counts.Model >= 0 && counts.Drawing >= 0 && counts.All == (long)counts.Model + counts.Drawing;

    private Dictionary<string, Counts> Read()
    {
        try
        {
            if (File.Exists(file))
                return JsonSerializer.Deserialize<Dictionary<string, Counts>>(protector.Unprotect(File.ReadAllBytes(file))) ?? [];
        }
        catch (Exception e) when (IsCacheError(e))
        {
            logger?.LogWarning(e, "无法验证项目图档统计缓存，将按当前引用重新计算。");
        }
        return [];
    }

    internal async Task SaveAsync(Dictionary<string, Counts> values, CancellationToken ct)
    {
        var staging = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var bytes = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(values));
            await File.WriteAllBytesAsync(staging, bytes, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(staging, file, overwrite: true);
        }
        catch (Exception e) when (IsCacheError(e))
        {
            logger?.LogWarning(e, "项目图档统计缓存未能保存，当前查询结果仍有效。");
        }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception e) when (IsCacheError(e)) { logger?.LogDebug(e, "无法清理统计缓存暂存文件。"); }
        }
    }

    private static bool IsCacheError(Exception e) => e is IOException or UnauthorizedAccessException
        or CryptographicException or JsonException or InvalidOperationException or NotSupportedException or ArgumentException;
}
