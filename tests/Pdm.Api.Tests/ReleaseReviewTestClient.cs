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
            var due=entry.RequiredMs;
            for(var page=1;page<=entry.PageCount;page++)
            {
                var pulse=new ReviewPulse(session,entry.Key,page,entry.PageCount,status.Revision,Assigned:assigned);
                status=await Send(pulse);
                var ms=page<entry.PageCount ? status.Timing.SheetSeconds*1000 : Math.Max(due,entry.PageCount>1?status.Timing.SheetSeconds*1000:0);
                due-=ms;
                while(ms>0)
                {
                    var wait=(int)Math.Min(ms,1200);
                    await Task.Delay(wait+20);
                    ms-=wait;
                    status=await Send(pulse);
                }
                if(page<entry.PageCount) Assert.False(status.Complete);
            }
        }
        Assert.True(status.Complete);
    }
}
