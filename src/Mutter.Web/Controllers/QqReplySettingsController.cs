using Microsoft.AspNetCore.Mvc;
using Mutter.Core.Configuration;
using Mutter.Core.Services;
using Mutter.Infrastructure.Repositories;

namespace Mutter.Web.Controllers;

[ApiController]
[Route("api/qq/reply-settings")]
public sealed class QqReplySettingsController(QqReplySettingsStore store, RichUiCapability richUi) : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => Ok(new
    {
        settings = store.Current,
        store.HasOverride,
        store.RestartRequired,
        allowListGroupCount = richUi.Options.GroupAllowList.Count,
        richUi.InteractionEventsReady
    });

    [HttpPut]
    public async Task<IActionResult> Save([FromBody] QqReplySettings settings, CancellationToken ct)
    {
        if (settings.KeyboardMode is not ("None" or "Command" or "Callback"))
            return BadRequest(new { error = "无效的按钮模式" });
        await store.SaveAsync(settings, ct);
        return Get();
    }

    [HttpDelete]
    public async Task<IActionResult> Reset(CancellationToken ct)
    {
        await store.SaveAsync(null, ct);
        return Get();
    }
}
