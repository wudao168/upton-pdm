using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ArchiveBatchPayloadApiTests
{
    [Fact]
    public async Task ArchivePayloadUsesConfiguredLimitBeforeAuthorizationReadsBody()
    {
        const int mib = 1024 * 1024;
        await using var baseFactory = new PdmApiFactory();
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0",
                    ["Kestrel:Endpoints:LanHttp:Url"] = "http://127.0.0.1:0"
                })));
        factory.UseKestrel(0);
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var user = (await repository.FindUserAsync("admin", default))!;
        client.DefaultRequestHeaders.Authorization = new("Bearer",
            factory.Services.GetRequiredService<ITokenIssuer>().Issue(user, TimeSpan.FromHours(1)));

        // Reproduce a manifest the size of the reported batch, over Kestrel's default.
        using var accepted = await client.PostAsync("/api/archive-batches", CreateManifest(75 * mib));
        Assert.Equal(HttpStatusCode.BadRequest, accepted.StatusCode);
        Assert.Contains("整批提交缺少图档清单", await ReadMessageAsync(accepted));

        var previous = await repository.GetArchiveWarningPolicyAsync(default);
        await repository.SaveArchiveWarningPolicyAsync(new ArchiveWarningPolicy
        {
            Revision = previous.Revision,
            MaxBatchRequestMiB = 16
        }, default);
        var limits = await client.GetFromJsonAsync<JsonElement>("/api/archive-batch-limits");
        Assert.Equal(16 * mib, limits.GetProperty("maxRequestBytes").GetInt32());

        using var rejected = await client.PostAsync("/api/archive-batches", CreateManifest(16 * mib + 1));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
        Assert.Contains("16 MiB 上限，本批尚未提交", await ReadMessageAsync(rejected));

        using var chunked = new HttpRequestMessage(HttpMethod.Post, "/api/archive-batches")
        {
            Content = CreateManifest(17 * mib)
        };
        chunked.Headers.TransferEncodingChunked = true;
        using var rejectedChunked = await client.SendAsync(chunked);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, rejectedChunked.StatusCode);
        Assert.Contains("16 MiB 上限，本批尚未提交", await ReadMessageAsync(rejectedChunked));
    }

    private static async Task<string?> ReadMessageAsync(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString();

    private static ByteArrayContent CreateManifest(int size)
    {
        var prefix = Encoding.UTF8.GetBytes("{\"files\":null,\"padding\":\"");
        var suffix = Encoding.UTF8.GetBytes("\"}");
        var bytes = GC.AllocateUninitializedArray<byte>(size);
        prefix.CopyTo(bytes, 0);
        bytes.AsSpan(prefix.Length, size - prefix.Length - suffix.Length).Fill((byte)'x');
        suffix.CopyTo(bytes, size - suffix.Length);
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/json");
        return content;
    }
}
