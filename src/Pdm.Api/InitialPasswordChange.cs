using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

internal static class InitialPasswordChange
{
    internal const string RequiredCode = "initial_password_change_required";

    internal static IResult Required(bool scheduled = false, int statusCode = StatusCodes.Status409Conflict) => Results.Problem(
        scheduled ? "此账号下次登录须修改密码，请使用当前密码在网页版或桌面客户端完成。" : "首次登录须修改初始密码，请在网页版或桌面客户端完成。",
        statusCode: statusCode, title: scheduled ? "登录须修改密码" : "首次登录须修改密码",
        extensions: new Dictionary<string, object?> { ["code"] = RequiredCode });

    internal static void ValidateNewPassword(string? password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 8
            || !password.Any(char.IsLetter) || !password.Any(char.IsDigit))
            throw new PdmRuleException("新密码至少 8 位，且必须包含字母和数字。");
        if (password.Contains("upton", StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("新密码不得包含 upton（不区分大小写）。");
    }
}
