using System.Net.Http.Json;
using Upton.Pdm.Application;

namespace Upton.Pdm.Api.Tests;

internal static class ReleaseReviewTestClient
{
    internal static async Task ViewAsync(HttpClient client, Guid taskId, bool assigned=false)
    {
        var session=Guid.NewGuid().ToString();
        async Task<ReviewProgress> Send(ReviewPulse pulse)
        {
            var response=await client.PostAsJsonAsync($"/api/release-review-progress/{taskId}", pulse);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<ReviewProgress>())!;
        }
        var status=await Send(new(session, Assigned:assigned));
        Assert.False(status.Complete);
        // Real HTTPS test server pipeline. Clients never supply duration or an "already read" flag.
        foreach(var entry in status.Entries)
        {
            for(var page=1;page<=entry.PageCount;page++)
            {
                var pulse=new ReviewPulse(session,entry.Key,page,entry.PageCount,status.Revision,Assigned:assigned);
                status=await Send(pulse);
                // 高负载下过长的心跳间隔不会计入阅读时间。只按服务端回执推进，仍由服务端判断完成。
                var failures = 0;
                while (true)
                {
                    var current = status.Entries.Single(row => row.Key == entry.Key);
                    var remaining = page < entry.PageCount
                        ? status.Timing.SheetSeconds * 1000L - current.PagesMs[page - 1]
                        : current.RequiredMs - current.ElapsedMs;
                    if (remaining <= 0) break;
                    await Task.Delay((int)Math.Min(remaining, 1000) + 20);
                    status=await Send(pulse);
                    var advanced = status.Entries.Single(row => row.Key == entry.Key).ElapsedMs > current.ElapsedMs;
                    failures = advanced ? 0 : failures + 1;
                    Assert.True(failures < 5, $"第 {page} 页连续五次未累计有效审核时长，剩余 {remaining} 毫秒。");
                }
                if(page<entry.PageCount) Assert.False(status.Complete);
            }
        }
        Assert.True(status.Complete);
    }
}
