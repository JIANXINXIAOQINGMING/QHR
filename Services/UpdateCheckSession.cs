namespace QHR.Services;

// 由主窗口的 UI 线程调用。启动提醒和手动检查只共享进行中的请求。
internal sealed class UpdateCheckSession(Func<CancellationToken, Task<GitHubReleaseInfo>> query) : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private Task<GitHubReleaseInfo>? _pending;
    private bool _startupChecked;
    private bool _manualRequested;

    public CancellationToken Token => _lifetime.Token;

    public async Task<GitHubReleaseInfo?> CheckOnStartupAsync()
    {
        if (_startupChecked || _manualRequested || _lifetime.IsCancellationRequested) return null;
        _startupChecked = true;
        try
        {
            var release = await QueryAsync();
            // 用户已点开检查时，由手动流程显示结果，不再叠加启动通知。
            return !_manualRequested && !_lifetime.IsCancellationRequested && release.HasUpdate ? release : null;
        }
        catch (Exception)
        {
            // 离线、超时或更新源不可用都不应打断考勤查看。
            return null;
        }
    }

    public Task<GitHubReleaseInfo> CheckManuallyAsync()
    {
        _manualRequested = true;
        return QueryAsync();
    }

    private Task<GitHubReleaseInfo> QueryAsync()
    {
        if (_pending is not { IsCompleted: false }) _pending = query(Token);
        return _pending;
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
