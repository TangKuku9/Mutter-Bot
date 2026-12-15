namespace Mutter.Core.Services;

/// <summary>在格式化前统一处理，文件、控制台和实时面板使用相同策略。</summary>
public static class LogPrivacy
{
    public static bool IncludeContent { get; set; }
    public static string Content(string? text) => IncludeContent ? text ?? "" : "[已隐藏]";
}
