namespace GithubReleaseWatch;

/// <summary>优先使用 Release 自带的 HTML，仅在缺失时并发受限地调用 GitHub 渲染。</summary>
internal static class ReleaseMarkdownService
{
    private static readonly SemaphoreSlim RenderSlots = new(4);

    public static Task RenderAsync(IEnumerable<ReleaseInfo> releases, string owner, string repo) =>
        Task.WhenAll(releases.Where(r => !r.Draft && string.IsNullOrEmpty(r.BodyHtml))
            .Select(r => RenderOneAsync(r, owner, repo)));

    private static async Task RenderOneAsync(ReleaseInfo release, string owner, string repo)
    {
        if (!string.IsNullOrWhiteSpace(release.BodyHtmlFragment) || string.IsNullOrWhiteSpace(release.Body))
        {
            release.BodyHtml = GitHubHtmlPage.Wrap(release.BodyHtmlFragment);
            return;
        }
        await RenderSlots.WaitAsync();
        try
        {
            var html = await GitHubApi.RenderMarkdownAsync(release.Body, owner, repo);
            release.BodyHtml = GitHubHtmlPage.Wrap(html);
        }
        catch
        {
            release.BodyHtml = GitHubHtmlPage.Wrap($"<pre>{System.Net.WebUtility.HtmlEncode(release.Body)}</pre>");
        }
        finally { RenderSlots.Release(); }
    }
}
