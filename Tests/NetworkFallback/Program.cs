using System.Net;
using System.Net.Http;
using System.Text.Json;
using QHR.Models;
using QHR.Services;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Holiday timeout tries the next source", HolidayAlternateSourceAsync),
    ("All holiday sources time out and preserve cache", HolidayCachedFallbackAsync),
    ("No holiday cache returns a visible fallback warning", HolidayNoCacheAsync),
    ("Cache-only holiday read makes no requests", HolidayCacheOnlyAsync),
    ("Caller cancellation stops holiday retries", HolidayCancellationAsync),
    ("Next-year holiday lookup preserves caller cancellation", HolidayNextYearCancellationAsync),
    ("QHR timeout preserves encrypted attendance", QhrCachedFallbackAsync),
    ("QHR timeout without cache has a Chinese explanation", QhrNoCacheAsync),
    ("Caller cancellation does not become a QHR fallback", QhrCancellationAsync),
    ("Offline QHR makes no requests", QhrOfflineAsync),
    ("Approval timeouts retain fresh cards and cached deductions", QhrApprovalTimeoutAsync),
    ("Holiday failure does not block the attendance refresh", CombinedRefreshAsync)
};

var failed = 0;
foreach (var test in tests)
{
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"FAIL {test.Name}: {ex}");
    }
}
Console.WriteLine($"{tests.Length - failed}/{tests.Length} passed");
return failed == 0 ? 0 : 1;

static async Task HolidayAlternateSourceAsync()
{
    using var fixture = new Fixture();
    var year = DateTime.Today.Year;
    using var handler = new StubHandler(async (request, token) =>
    {
        if (request.RequestUri!.Host == "primary.invalid" && request.RequestUri.AbsolutePath == $"/{year}.json")
            return await WaitForCancellationAsync(token);
        return JsonResponse(new { days = new[] { new { date = $"{year}-10-01", name = "国庆节", isOffDay = true } } });
    });
    using var service = fixture.CreateHolidayService(handler);
    var result = await service.GetCalendarAsync(new(year, 1, 1), new(year, 12, 31), forceSync: true);
    Check(result.ContainsKey(new(year, 10, 1)), "Alternate source did not supply the holiday");
    Check(handler.Hosts.Contains("fastly.jsdelivr.net"), "Timeout did not try the alternate source");
}

static async Task HolidayCachedFallbackAsync()
{
    using var fixture = new Fixture();
    var path = await fixture.SaveHolidayCacheAsync();
    var before = await File.ReadAllBytesAsync(path);
    using var handler = new StubHandler((_, token) => WaitForCancellationAsync(token));
    using var service = fixture.CreateHolidayService(handler);
    var year = DateTime.Today.Year;
    var result = await service.GetCalendarAsync(new(year, 1, 1), new(year, 12, 31), forceSync: true);
    Check(result.ContainsKey(new(year, 10, 1)), "Holiday cache was lost");
    Check(handler.RequestCount == 3, "Not all holiday sources were attempted");
    Check(service.LastStatus.Contains("超时") && service.LastStatus.Contains("本地缓存"), "Missing Chinese fallback status");
    Check(before.SequenceEqual(await File.ReadAllBytesAsync(path)), "Timeout modified the holiday cache");
}

static async Task HolidayNoCacheAsync()
{
    using var fixture = new Fixture();
    using var handler = new StubHandler((_, token) => WaitForCancellationAsync(token));
    using var service = fixture.CreateHolidayService(handler);
    var year = DateTime.Today.Year;
    var result = await service.GetCalendarAsync(new(year, 1, 1), new(year, 12, 31), forceSync: true);
    Check(result.Count == 0, "No-cache fallback invented holiday records");
    Check(service.LastStatus.Contains("超时") && service.LastStatus.Contains("无本地缓存"), "No-cache warning is missing");
}

static async Task HolidayCacheOnlyAsync()
{
    using var fixture = new Fixture();
    await fixture.SaveHolidayCacheAsync();
    using var handler = new StubHandler((_, _) => throw new Exception("Unexpected network request"));
    using var service = fixture.CreateHolidayService(handler);
    var year = DateTime.Today.Year;
    var result = await service.GetCalendarAsync(new(year, 1, 1), new(year, 12, 31), forceSync: true, useCacheOnly: true);
    Check(result.Count == 1 && handler.RequestCount == 0, "Cache-only read contacted the network");
}

static async Task HolidayCancellationAsync()
{
    using var fixture = new Fixture();
    await fixture.SaveHolidayCacheAsync();
    using var source = new CancellationTokenSource();
    using var handler = new StubHandler((_, token) =>
    {
        source.Cancel();
        return WaitForCancellationAsync(token);
    });
    using var service = fixture.CreateHolidayService(handler);
    var year = DateTime.Today.Year;
    await ExpectCancellationAsync(() => service.GetCalendarAsync(
        new(year, 1, 1), new(year, 12, 31), forceSync: true, cancellationToken: source.Token));
    Check(handler.RequestCount == 1, "Caller cancellation retried another source");
}

static async Task HolidayNextYearCancellationAsync()
{
    using var fixture = new Fixture();
    using var source = new CancellationTokenSource();
    var year = DateTime.Today.Year;
    using var handler = new StubHandler((request, token) =>
    {
        if (request.RequestUri!.AbsolutePath.Contains($"{year + 1}.json"))
        {
            source.Cancel();
            return WaitForCancellationAsync(token);
        }
        return Task.FromResult(JsonResponse(new { days = new[] { new { date = $"{year}-10-01", name = "国庆节", isOffDay = true } } }));
    });
    using var service = fixture.CreateHolidayService(handler);
    await ExpectCancellationAsync(() => service.GetCalendarAsync(
        new(year, 1, 1), new(year, 12, 31), forceSync: true, cancellationToken: source.Token));
    Check(handler.RequestCount == 2, "Next-year cancellation was swallowed or retried");
}

static async Task QhrCachedFallbackAsync()
{
    using var fixture = new Fixture();
    var cache = await fixture.CreateAttendanceCacheAsync();
    var before = await File.ReadAllBytesAsync(cache.CachePath);
    using var handler = new StubHandler((_, token) => WaitForCancellationAsync(token));
    using var client = fixture.CreateQhrClient(handler, cache);
    var result = await client.FetchAttendanceAsync(fixture.Record.Date, fixture.Record.Date);
    Check(result.Count == 1 && result[0].DelayedDeductionMinutes == 30, "Cached attendance or deductions were lost");
    Check(client.LastCacheStatus.Contains("QHR请求超时") && client.LastCacheStatus.Contains("本地"), "Missing QHR timeout status");
    Check(before.SequenceEqual(await File.ReadAllBytesAsync(cache.CachePath)), "Timeout overwrote encrypted attendance");
}

static async Task QhrNoCacheAsync()
{
    using var fixture = new Fixture();
    using var handler = new StubHandler((_, token) => WaitForCancellationAsync(token));
    using var client = fixture.CreateQhrClient(handler);
    try
    {
        await client.FetchAttendanceAsync(fixture.Record.Date, fixture.Record.Date);
        throw new Exception("Expected a no-cache error");
    }
    catch (InvalidOperationException ex)
    {
        var message = NetworkFailure.GetMessage(ex, "数据服务");
        Check(message.Contains("QHR请求超时") && message.Contains("没有所选月份的考勤缓存"), "No-cache explanation was stripped");
        Check(!message.Contains("A task was canceled"), "Raw cancellation error leaked to the user");
    }
}

static async Task QhrCancellationAsync()
{
    using var fixture = new Fixture();
    var cache = await fixture.CreateAttendanceCacheAsync();
    using var source = new CancellationTokenSource();
    using var handler = new StubHandler((_, token) =>
    {
        source.Cancel();
        return WaitForCancellationAsync(token);
    });
    using var client = fixture.CreateQhrClient(handler, cache);
    await ExpectCancellationAsync(() => client.FetchAttendanceAsync(
        fixture.Record.Date, fixture.Record.Date, cancellationToken: source.Token));
    Check(handler.RequestCount == 1, "QHR caller cancellation retried");
}

static async Task QhrOfflineAsync()
{
    using var fixture = new Fixture();
    var cache = await fixture.CreateAttendanceCacheAsync();
    using var handler = new StubHandler((_, _) => throw new Exception("Unexpected network request"));
    using var client = fixture.CreateQhrClient(handler, cache, offlineOnly: true);
    var result = await client.FetchAttendanceAsync(fixture.Record.Date, fixture.Record.Date);
    Check(result.Count == 1 && handler.RequestCount == 0, "Offline QHR contacted the network");
}

static async Task QhrApprovalTimeoutAsync()
{
    using var fixture = new Fixture();
    var cache = await fixture.CreateAttendanceCacheAsync();
    using var handler = new StubHandler(async (request, token) =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.Contains("atree!")) return await WaitForCancellationAsync(token);
        if (path.Contains("portal/custom"))
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://qhr.invalid/sso?test=1");
            return response;
        }
        if (request.RequestUri.Query.Contains("test=1"))
        {
            var response = JsonResponse(new { });
            response.Headers.TryAddWithoutValidation("Set-Cookie", "MCHRID=test-session; Path=/");
            return response;
        }
        if (path.EndsWith(".220302"))
            return JsonResponse(new { rows = new[]
            {
                new { SHIFTTERM = fixture.Record.Date.ToString("yyyy-MM-dd"), CARDTIME = $"{fixture.Record.Date:yyyy-MM-dd} 09:00:00" },
                new { SHIFTTERM = fixture.Record.Date.ToString("yyyy-MM-dd"), CARDTIME = $"{fixture.Record.Date:yyyy-MM-dd} 22:00:00" }
            } });
        if (path.EndsWith(".220398")) return JsonResponse(new { rows = Array.Empty<object>() });
        throw new Exception($"Unexpected request path: {path}");
    });
    using var client = fixture.CreateQhrClient(handler, cache);
    var progress = new RecordedProgress();
    var result = await client.FetchAttendanceAsync(fixture.Record.Date, fixture.Record.Date, progress);
    Check(result.Count == 1 && result[0].ClockOut?.Hour == 22, "Approval timeout discarded fresh cards");
    Check(result[0].DelayedDeductionMinutes == 30 && result[0].LeaveEntries.Count == 1, "Approval timeout erased cached deductions");
    Check(progress.Messages.Any(item => item.Contains("延时工时接口请求超时")) &&
          progress.Messages.Any(item => item.Contains("请假申请接口请求超时")), "Approval timeout has no stage-specific explanation");
    Check(client.LastCacheStatus.Contains("延时工时接口请求超时") &&
          client.LastCacheStatus.Contains("请假申请接口请求超时"), "Final status hid the incomplete sync");
}

static async Task CombinedRefreshAsync()
{
    using var fixture = new Fixture();
    var cache = await fixture.CreateAttendanceCacheAsync();
    using var qhrHandler = new StubHandler((_, _) => throw new Exception("Unexpected network request"));
    using var holidayHandler = new StubHandler((_, token) => WaitForCancellationAsync(token));
    using var qhr = fixture.CreateQhrClient(qhrHandler, cache, offlineOnly: true);
    using var holidays = fixture.CreateHolidayService(holidayHandler);
    var attendanceTask = qhr.FetchAttendanceAsync(fixture.Record.Date, fixture.Record.Date);
    var calendarTask = holidays.GetCalendarAsync(
        new(fixture.Record.Date.Year, 1, 1), new(fixture.Record.Date.Year, 12, 31), forceSync: true);
    await Task.WhenAll(attendanceTask, calendarTask);
    Check((await attendanceTask).Count == 1, "Holiday failure blocked attendance");
    Check((await calendarTask).Count == 0 && holidays.LastStatus.Contains("无本地缓存"), "Holiday failure was not explained");
}

static async Task<HttpResponseMessage> WaitForCancellationAsync(CancellationToken token)
{
    await Task.Delay(Timeout.InfiniteTimeSpan, token);
    throw new Exception("Unreachable");
}

static HttpResponseMessage JsonResponse(object value) => new(HttpStatusCode.OK)
{
    Content = new StringContent(JsonSerializer.Serialize(value))
};

static async Task ExpectCancellationAsync(Func<Task> action)
{
    try { await action(); }
    catch (OperationCanceledException) { return; }
    throw new Exception("Caller cancellation was swallowed");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

sealed class Fixture : IDisposable
{
    private readonly string _fixturesRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "fixtures"));
    public string DirectoryPath { get; }
    public AttendanceRecord Record { get; } = new()
    {
        Date = DateOnly.FromDateTime(DateTime.Today),
        ClockIn = DateTime.Today.AddHours(9),
        ClockOut = DateTime.Today.AddHours(21),
        CardTimes = [DateTime.Today.AddHours(9), DateTime.Today.AddHours(21)],
        DelayedDeductionMinutes = 30,
        LeaveEntries = [new LeaveEntry { Kind = LeaveKind.Personal, Hours = 1 }]
    };

    public Fixture()
    {
        DirectoryPath = Path.Combine(_fixturesRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
    }

    public HolidayService CreateHolidayService(StubHandler handler) => new(
        Path.Combine(DirectoryPath, "holidays"),
        new AppSettings { HolidaySourceUrl = "https://primary.invalid/{year}.json" },
        new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromMilliseconds(75) });

    public QhrClient CreateQhrClient(StubHandler handler, EncryptedAttendanceCache? cache = null, bool offlineOnly = false) =>
        new("https://qhr.invalid", "test-token", cache, offlineOnly,
            new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromMilliseconds(75) });

    public async Task<string> SaveHolidayCacheAsync()
    {
        var directory = Path.Combine(DirectoryPath, "holidays");
        Directory.CreateDirectory(directory);
        var year = DateTime.Today.Year;
        var path = Path.Combine(directory, $"{year}.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new[]
        {
            new HolidayInfo { Date = new(year, 10, 1), Name = "国庆节", IsOffDay = true }
        }));
        return path;
    }

    public async Task<EncryptedAttendanceCache> CreateAttendanceCacheAsync()
    {
        var cache = new EncryptedAttendanceCache(DirectoryPath, "test-account");
        await cache.SaveAsync([Record]);
        await cache.MarkLeaveApprovalBackfillCompletedAsync();
        return cache;
    }

    public void Dispose()
    {
        var resolved = Path.GetFullPath(DirectoryPath);
        var prefix = _fixturesRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!resolved.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileName(resolved), "N", out _))
            throw new InvalidOperationException("Unexpected fixture directory");
        Directory.Delete(resolved, recursive: true);
    }
}

sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    private int _requestCount;
    public int RequestCount => _requestCount;
    public List<string> Hosts { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _requestCount);
        lock (Hosts) Hosts.Add(request.RequestUri!.Host);
        return respond(request, cancellationToken);
    }
}

sealed class RecordedProgress : IProgress<string>
{
    public List<string> Messages { get; } = [];
    public void Report(string value) => Messages.Add(value);
}
