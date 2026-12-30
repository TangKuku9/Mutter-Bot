using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Mutter.Web.Models;
using Mutter.Web.Services;

internal static class UpdateMirrorChecks
{
    // v261228 的公开 Release 原件。保留原始字节，离线验证客户端内置公钥。
    private static byte[] Fixture(string suffix)
    {
        using var stream = typeof(UpdateMirrorChecks).Assembly.GetManifestResourceStream("update-v261228.json" + suffix)!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        var bytes = Fixture("");
        var signature = Fixture(".sig");
        var hosts = UpdateService.MirrorHosts;
        var calls = new List<string>();
        var direct = true;
        var badSignature = false;
        var missingSignature = false;
        using var http = new TestHttp(request =>
        {
            var uri = request.RequestUri!;
            calls.Add(uri.AbsoluteUri);
            if (!direct && uri.Host == "github.com") throw new HttpRequestException("offline");
            if (uri.Host == "api.github.com") throw new InvalidOperationException("不应回退旧接口");
            if (!uri.AbsolutePath.EndsWith(".sig")) return Response(bytes);
            if (missingSignature) return new HttpResponseMessage(HttpStatusCode.NotFound);
            return badSignature || uri.Host == hosts[0] ? Response("invalid"u8.ToArray()) : Response(signature);
        });
        UpdateService Service() => new(http, new UpdateSettingsStore(NullLogger<UpdateSettingsStore>.Instance),
            NullLogger<UpdateService>.Instance);
        var probe = await Service().TestSourceAsync(new UpdateSettingsDto().ToSettings(), default);
        check(probe.Reachable && probe.MirrorHost is null && probe.SignatureStatus == "valid" &&
              calls.Count == 2 && calls.All(url => url.StartsWith(UpdateService.OfficialManifestUrl)),
            "官方源直连可用时无需配置且不访问第三方");

        calls.Clear();
        badSignature = true;
        var invalid = await Service().GetStatusAsync();
        check(invalid.Info.SignatureStatus == "invalid" && invalid.Plan is null && calls.Count == 2,
            "官方源验签失败时不回退镜像或旧版 API");

        calls.Clear();
        direct = false;
        badSignature = false;
        var updates = Service();
        var fallback = await updates.GetStatusAsync();
        var cached = await updates.GetStatusAsync();
        check(fallback.Info.Source == "mirror" && fallback.Info.MirrorHost == hosts[1] &&
              fallback.Info.SignatureStatus == "valid" && cached.Info.MirrorHost == hosts[1] &&
              calls.Count == 6 && calls.Contains($"https://{hosts[1]}/{UpdateService.OfficialManifestUrl}.sig"),
            "GitHub 不可达时跳过错误签名镜像，并缓存验签通过的清单");
        missingSignature = true;
        var unsigned = await updates.TestSourceAsync(new UpdateSettings(), default);
        check(!unsigned.Reachable && unsigned.Error?.Contains(hosts[1]) == true,
            "测试更新源绕过缓存，所有镜像缺少签名时明确失败");

        calls.Clear();
        var custom = await updates.TestSourceAsync(new UpdateSettings
        {
            Source = "custom", ManifestUrl = "https://example.com/update.json"
        }, default);
        check(!custom.Reachable && calls.Count == 2 && calls.All(url => new Uri(url).Host == "example.com"),
            "手动指定的源不自动切换");

        var manifest = UpdateManifest.TryParse(bytes, out _)!;
        var asset = manifest.Assets.First(a => a.Kind == "app");
        var github = new Uri(new Uri(UpdateService.OfficialManifestUrl), asset.Url).AbsoluteUri;
        var urls = UpdateService.OfficialAssetUrls(manifest, asset, github, hosts[1]);
        check(urls[0].StartsWith($"https://{hosts[1]}/https://github.com/") &&
              urls.All(url => url.EndsWith("/releases/download/v261228/" + asset.Name)),
            "镜像清单优先从同一镜像下载并固定发布版本");
        var privateUrl = github + "?token=private";
        check(UpdateService.OfficialAssetUrls(manifest, asset, privateUrl, null).SequenceEqual([privateUrl]),
            "不把带参数的下载地址转发给镜像");

        await CheckDownloadAsync(UpdateService.OfficialAssetUrls(manifest, asset, github, null), check);
    }

    private static async Task CheckDownloadAsync(string[] urls, Action<bool, string> check)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var exe = OperatingSystem.IsWindows() ? "mutter-bot.exe" : "mutter-bot";
            using var entry = zip.CreateEntry("package/" + exe).Open();
            entry.Write("test"u8);
        }
        var bytes = buffer.ToArray();
        var requests = new List<string>();
        using var http = new TestHttp(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            if (url == urls[0])
            {
                var shortRead = Response(bytes[..32]);
                shortRead.Content.Headers.ContentLength = bytes.Length;
                return shortRead;
            }
            if (url == urls[1]) return new HttpResponseMessage(HttpStatusCode.BadGateway);
            if (request.Headers.Range?.Ranges.Single().From != 32) throw new InvalidOperationException("断点丢失");
            var resumed = Response(bytes[32..]);
            resumed.StatusCode = HttpStatusCode.PartialContent;
            resumed.Content.Headers.ContentRange = new ContentRangeHeaderValue(32, bytes.Length - 1, bytes.Length);
            return resumed;
        });
        using var host = new HostBuilder().Build();
        var temp = Directory.CreateTempSubdirectory("mutter-update-check-");
        try
        {
            var lifetime = (IHostApplicationLifetime)host.Services.GetService(typeof(IHostApplicationLifetime))!;
            var updater = new UpdateApplier(http, lifetime, NullLogger<UpdateApplier>.Instance, temp.FullName);
            var plan = new SelfUpdatePlan("261228", "test.zip", urls[0], bytes.Length, "full",
                Convert.ToHexString(SHA256.HashData(bytes)), null, null, true, urls[1..]);
            updater.StartStage(plan);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (updater.GetProgress().Active) await Task.Delay(20, deadline.Token);
            var progress = updater.GetProgress();
            check(progress.Staged && requests.SequenceEqual(urls) && progress.MirrorHost == new Uri(urls[2]).Host,
                $"直连中断后跨镜像续传，校验 SHA256 并暂存 {progress.Error}");
        }
        finally { temp.Delete(recursive: true); }
    }

    private static HttpResponseMessage Response(byte[] bytes) => new() { Content = new ByteArrayContent(bytes) };

    private sealed class TestHttp(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(send(request));
    }
}
