namespace CallJot.Plugins;

internal static class Updates
{
    internal const string Repository = "https://github.com/BeiChen-CN/CallJot";
    internal static readonly Version Current = new(typeof(Updates).Assembly.GetName().Version!.ToString(3));
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };

    internal static Version ParseVersion(string tag)
    {
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version) || version.Build < 0)
            throw new InvalidDataException("无法识别发布版本");
        return new Version(version.Major, version.Minor, version.Build);
    }

    internal static async Task<Version> LatestAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, Repository + "/releases/latest");
        request.Headers.UserAgent.ParseAdd($"CallJot/{Current}");
        using var access = Settings.NetworkPolicy.Begin(cancellationToken);
        using var response = await Client.SendAsync(request, access.Token);
        const string prefix = Repository + "/releases/tag/";
        if (response.Headers.Location is not { IsAbsoluteUri: true } destination ||
            !destination.AbsoluteUri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("未找到正式发布版本");
        return ParseVersion(destination.AbsoluteUri[prefix.Length..]);
    }
}
