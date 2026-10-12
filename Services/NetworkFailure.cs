using System.Net;
using System.Net.Http;

namespace QHR.Services;

internal static class NetworkFailure
{
    // HttpClient 超时也抛出取消异常，只有调用方的令牌被取消才应中止回退。
    public static bool IsCallerCancellation(Exception exception, CancellationToken cancellationToken) =>
        exception is OperationCanceledException && cancellationToken.IsCancellationRequested;

    public static string GetMessage(Exception exception, string serviceName)
    {
        // 保留调用处已经补充了请求阶段和缓存情况的中文说明。
        if (exception is InvalidOperationException && exception.InnerException is not null)
            return exception.Message;

        var errors = new List<Exception>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
            errors.Add(current);

        if (errors.Any(item => item.Message.Contains("MCHRID", StringComparison.OrdinalIgnoreCase)) ||
            (serviceName is "QHR" or "数据服务" &&
             errors.Any(item => item is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } ||
                                item.Message.Contains("401", StringComparison.OrdinalIgnoreCase))))
            return "QHR 会话已失效，请退出后重新登录。";

        if (errors.Any(item => item is OperationCanceledException or TimeoutException))
            return $"{serviceName}请求超时，请检查网络或稍后重试。";

        if (errors.OfType<HttpRequestException>().FirstOrDefault() is { } requestError)
        {
            return requestError.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => $"无法解析{serviceName}服务器地址，请检查网络和 DNS 设置。",
                HttpRequestError.SecureConnectionError => $"无法与{serviceName}建立安全连接，请检查系统时间、代理和证书设置。",
                _ => $"无法连接{serviceName}，请检查公司网络、代理或防火墙设置，稍后重试。"
            };
        }

        return exception.Message;
    }
}
