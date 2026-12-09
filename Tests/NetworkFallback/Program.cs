using System.Net;
using System.Net.Http;
using System.Text.Json;
using QHR.Models;
using QHR.Services;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Startup only notifies once for a higher version", UpdateReminderAsync),
    ("Manual checks share an active query and then refresh", ConcurrentUpdateCheckAsync),
    ("Startup failures stay quiet and closing cancels the check", UpdateFailureAsync),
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
    ("Holiday rate choices survive reopening and are isolated by account and date", QhrHolidayRatePersistenceAsync),
    ("Approval timeouts retain fresh cards and cached deductions", QhrApprovalTimeoutAsync),
    ("Backfill legacy deduction intervals and retain them offline", QhrDelayBackfillAsync),
    ("Ignore sibling attendance envelopes without losing separate delay rows", SiblingDelayRowsAsync),
    ("Match the approved 125 minutes to the deduction fields, not punches or workflow times", SameRowDelayTimesAsync),
    ("Failed multi-day approval preserves deductions through the last day", MultiDayFailureAsync),
    ("Partial same-day leave sync preserves personal leave exactly once", PartialLeaveAsync),
    ("Partial approval refresh, pagination, revocation and cross-month leave", ApprovalReconciliationAsync),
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

static GitHubReleaseInfo Release(Version version) =>
    new(version, version.ToString(), "", "", null, null, 0);

static async Task UpdateReminderAsync()
{
    var current = LocalUpdateService.CurrentVersion;
    foreach (var version in new[] { new Version(0, 0, 1, 0), current, new Version(current.Major + 1, 0, 0, 0) })
    {
        var calls = 0;
        using var session = new UpdateCheckSession(_ =>
        {
            calls++;
            return Task.FromResult(Release(version));
        });
        var reminder = await session.CheckOnStartupAsync();
        Check(version > current ? reminder?.Version == version : reminder is null, "Wrong update indicator");
        Check(await session.CheckOnStartupAsync() is null && calls == 1, "Repeated startup query or notice");
    }
}

static async Task ConcurrentUpdateCheckAsync()
{
    var calls = 0;
    var pending = new TaskCompletionSource<GitHubReleaseInfo>();
    using var session = new UpdateCheckSession(_ =>
    {
        calls++;
        return pending.Task;
    });
    var startup = session.CheckOnStartupAsync();
    var manual = session.CheckManuallyAsync();
    var newer = Release(new Version(99, 0, 0, 0));
    pending.SetResult(newer);
    Check(await startup is null && await manual == newer && calls == 1, "Overlapping checks duplicated requests or prompts");
    Check(await session.CheckManuallyAsync() == newer && calls == 2, "Manual retry did not refresh");
}

static async Task UpdateFailureAsync()
{
    var calls = 0;
    using var session = new UpdateCheckSession(_ => ++calls == 1
        ? Task.FromException<GitHubReleaseInfo>(new HttpRequestException("offline"))
        : Task.FromResult(Release(new Version(99, 0, 0, 0))));
    Check(await session.CheckOnStartupAsync() is null, "Startup exposed a network failure");
    Check((await session.CheckManuallyAsync()).HasUpdate, "Failed startup blocked a manual retry");

    var closing = new UpdateCheckSession(async token =>
    {
        await Task.Delay(Timeout.Infinite, token);
        throw new Exception("Unreachable");
    });
    var check = closing.CheckOnStartupAsync();
    closing.Dispose();
    Check(await check.WaitAsync(TimeSpan.FromSeconds(2)) is null, "Closed window received a reminder");
}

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

static async Task QhrHolidayRatePersistenceAsync()
{
    using var fixture = new Fixture();
    using var handler = new StubHandler((_, _) => throw new Exception("Local edits must not contact QHR"));
    var cache = await fixture.CreateAttendanceCacheAsync();
    var day = fixture.Record.Date;
    var next = day.AddDays(1);
    await cache.SaveAsync([fixture.Record, new AttendanceRecord { Date = next }]);
    var other = new EncryptedAttendanceCache(fixture.DirectoryPath, "other-test-account");
    await other.SaveAsync([fixture.Record]);

    using (var client = fixture.CreateQhrClient(handler, cache, offlineOnly: true))
    {
        var changed = await client.SetHolidayWeekendRateAsync(day, true);
        Check(changed.HolidayUsesWeekendRate && changed.CardTimes.SequenceEqual(fixture.Record.CardTimes) &&
              changed.DelayedDeductions.Single().Minutes == 30 && changed.LeaveEntries.Single().Hours == 1,
              "Changing a rate lost attendance details");
    }

    var reopened = new EncryptedAttendanceCache(fixture.DirectoryPath, "test-account");
    using var offline = fixture.CreateQhrClient(handler, reopened, offlineOnly: true);
    var rows = await offline.FetchAttendanceAsync(day, next);
    Check(rows.Count == 2 && rows[0].HolidayUsesWeekendRate && !rows[1].HolidayUsesWeekendRate &&
          !(await other.LoadAsync()).Single().HolidayUsesWeekendRate, "Rate selection leaked or disappeared");
    await offline.SetHolidayWeekendRateAsync(day, false);
    Check(!(await cache.LoadAsync()).First().HolidayUsesWeekendRate, "Reverting to the default did not persist");
    try
    {
        await offline.SetHolidayWeekendRateAsync(next.AddDays(1), true);
        throw new Exception("A rate selection created attendance for a missing date");
    }
    catch (InvalidOperationException)
    {
        Check((await cache.LoadAsync()).Count == 2 && handler.RequestCount == 0, "Unexpected attendance or network request");
    }
}

static async Task QhrApprovalTimeoutAsync()
{
    using var fixture = new Fixture();
    var cache = await fixture.CreateAttendanceCacheAsync();
    using var noNetwork = new StubHandler((_, _) => throw new Exception("Local edits must not contact QHR"));
    using var editor = fixture.CreateQhrClient(noNetwork, cache, offlineOnly: true);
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
        {
            // This edit occurs after the refresh read its initial cache snapshot.
            await editor.SetHolidayWeekendRateAsync(fixture.Record.Date, true);
            return JsonResponse(new { rows = new[]
            {
                new { SHIFTTERM = fixture.Record.Date.ToString("yyyy-MM-dd"), CARDTIME = $"{fixture.Record.Date:yyyy-MM-dd} 09:00:00" },
                new { SHIFTTERM = fixture.Record.Date.ToString("yyyy-MM-dd"), CARDTIME = $"{fixture.Record.Date:yyyy-MM-dd} 22:00:00" }
            } });
        }
        if (path.EndsWith(".220398")) return JsonResponse(new { rows = Array.Empty<object>() });
        throw new Exception($"Unexpected request path: {path}");
    });
    using var client = fixture.CreateQhrClient(handler, cache);
    var progress = new RecordedProgress();
    var result = await client.FetchAttendanceAsync(fixture.Record.Date, fixture.Record.Date, progress);
    Check(result.Count == 1 && result[0].ClockOut?.Hour == 22, "Approval timeout discarded fresh cards");
    Check(result[0].HolidayUsesWeekendRate && (await cache.LoadAsync()).Single().HolidayUsesWeekendRate,
        "Refreshing attendance reverted a concurrent local holiday rate edit");
    Check(result[0].DelayedDeductionMinutes == 30 && result[0].DelayedDeductions.Single().HasRange &&
        result[0].LeaveEntries.Count == 1, "Approval timeout erased cached deductions");
    Check(progress.Messages.Any(item => item.Contains("延时工时接口请求超时")) &&
          progress.Messages.Any(item => item.Contains("请假申请接口请求超时")), "Approval timeout has no stage-specific explanation");
    Check(client.LastCacheStatus.Contains("延时工时接口请求超时") &&
          client.LastCacheStatus.Contains("请假申请接口请求超时"), "Final status hid the incomplete sync");
}

static async Task QhrDelayBackfillAsync()
{
    using var fixture = new Fixture();
    var cache = await fixture.CreateAttendanceCacheAsync();
    var old = fixture.Record.Date.AddMonths(-3);
    var detailDay = old.AddDays(-7 - (((int)old.DayOfWeek + 5) % 7)); // historical Tuesday
    var conflictDay = detailDay.AddDays(1);
    AttendanceRecord OldEnvelope(DateOnly day, double storedMinutes) => new()
    {
        Date = day, ClockIn = day.ToDateTime(new(9, 16)), ClockOut = day.ToDateTime(new(22, 58)),
        DelayedDeductionMinutes = storedMinutes, DelayedDeductions = [
            new("v29-envelope", day.ToDateTime(new(9, 16)), day.ToDateTime(new(22, 58)), storedMinutes)]
    };
    await cache.SaveAsync([fixture.Record, new AttendanceRecord { Date = old, DelayedDeductionMinutes = 120,
        ClockIn = old.ToDateTime(new(20, 0)), ClockOut = old.AddDays(1).ToDateTime(new(1, 0)) },
        OldEnvelope(detailDay, 822), OldEnvelope(conflictDay, 120)]);
    OvertimeRecord Calculate(AttendanceRecord day) => new OvertimeCalculator().Calculate([day],
        new Dictionary<DateOnly, HolidayInfo>(), new AppSettings()).Single();
    var provisional = Calculate((await cache.LoadAsync()).Single(row => row.Date == detailDay));
    Check(provisional.ActualDurationText == "3h58m" && provisional.HasUnverifiedDelay, "Old inferred envelope was still deducted before backfill");
    using var handler = new StubHandler((request, _) =>
    {
        var path = request.RequestUri!.AbsolutePath;
        HttpResponseMessage response;
        if (path.Contains("portal/custom"))
        {
            response = new(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://qhr.invalid/sso?test=1");
        }
        else if (request.RequestUri.Query.Contains("test=1"))
        {
            response = JsonResponse(new { });
            response.Headers.TryAddWithoutValidation("Set-Cookie", "MCHRID=test-session; Path=/");
        }
        else if (path.Contains("atree!")) response = JsonResponse(new[] { new { id = 49, data = new { } }, new { id = 7, data = new { } } });
        else if (path.EndsWith(".220302") || path.EndsWith(".220398")) response = JsonResponse(Array.Empty<object>());
        else if (path.Contains("glist!")) response = JsonResponse(new[] {
            new { FLOWID = 49, STATUS = "完成", AUTHKEY = "sample", ABSTRACTS = $"日期 {old:yyyy-MM-dd}" } });
        else if (path.EndsWith("formlist!sample")) response = JsonResponse(new object[] {
            new { ID = "outer", SHIFTTERM = $"{detailDay:yyyy-MM-dd}", BEGINTIME = "09:16", ENDTIME = "22:58", AMOUNT = 822,
                rows = new[] { new { ID = "actual-detail", BEGINTIME = "19:00", ENDTIME = "21:00", AMOUNT = 120 } } },
            new { ID = "conflict", SHIFTTERM = $"{conflictDay:yyyy-MM-dd}", BEGINTIME = "09:16", ENDTIME = "22:58", AMOUNT = 120 },
            new { ID = "a", SHIFTTERM = $"{old:yyyy-MM-dd}", BEGINTIME = "23:30", ENDTIME = "00:30", AMOUNT = 60 },
            new { ID = "b", BEGINTIME = $"{old:yyyy-MM-dd} 20:30:00", ENDTIME = $"{old:yyyy-MM-dd} 21:30:00" },
            new { ID = "b", BEGINTIME = $"{old:yyyy-MM-dd} 20:30:00", ENDTIME = $"{old:yyyy-MM-dd} 21:30:00" } });
        else throw new Exception($"Unexpected path: {path}");
        return Task.FromResult(response);
    });
    using var online = fixture.CreateQhrClient(handler, cache);
    await online.FetchAttendanceAsync(fixture.Record.Date, fixture.Record.Date);
    using var offline = fixture.CreateQhrClient(handler, cache, offlineOnly: true);
    var result = (await offline.FetchAttendanceAsync(old, old)).Single();
    var entries = result.DelayedDeductions;
    Check(entries.Count == 2 && entries.All(entry => entry.HasRange) && result.DelayedDeductionMinutes == 120,
        $"Historical entries were not parsed/backfilled: {online.LastCacheStatus}");
    Check(entries[0].Start == old.ToDateTime(new(20, 30)) && entries[1].End == old.AddDays(1).ToDateTime(new(0, 30))
        && result.ClockOut == old.AddDays(1).ToDateTime(new(1, 0)), "Wrong shift day, overnight end, or cached punches");
    var repaired = (await offline.FetchAttendanceAsync(detailDay, conflictDay)).ToDictionary(row => row.Date);
    var actual = Calculate(repaired[detailDay]);
    Check(repaired[detailDay].DelayedDeductions.Single().RecordId == "actual-detail" &&
        repaired[detailDay].DelayedDeductionMinutes == 120 && !actual.HasUnverifiedDelay &&
        actual.DelayDeductedHours == 2 && actual.ActualDurationText == "1h58m" && actual.MealAllowanceCount == 1,
        "Historical outer form was counted instead of or in addition to the verified child");
    var uncertain = Calculate(repaired[conflictDay]);
    Check(uncertain.DelayDeductedHours == 0 && uncertain.UnverifiedDelayMinutes == 120 &&
        uncertain.ActualDurationText == "3h58m", "Conflicting span swallowed the remaining overtime");
}

static object Candidate(DateOnly date, string key, int flow = 49) => new { FLOWID = flow, STATUS = "完成",
    AUTHKEY = key, ABSTRACTS = date.ToString("yyyy-MM-dd") };

static StubHandler ApprovalHandler(Func<int, int, object> list, Func<string, HttpResponseMessage> detail) =>
    new(async (request, token) =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.Contains("portal/custom"))
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://qhr.invalid/sso?test=1");
            return redirect;
        }
        if (request.RequestUri.Query.Contains("test=1"))
        {
            var response = JsonResponse(new { });
            response.Headers.TryAddWithoutValidation("Set-Cookie", "MCHRID=test-session; Path=/");
            return response;
        }
        if (path.Contains("atree!")) return JsonResponse(new[] { new { id = 49, data = new { } }, new { id = 7, data = new { } } });
        if (path.EndsWith(".220302") || path.EndsWith(".220398")) return JsonResponse(Array.Empty<object>());
        if (path.Contains("glist!"))
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = json.RootElement;
            return JsonResponse(list(root.GetProperty("form").GetProperty("appParam").GetProperty("TREEID").GetInt32(),
                root.GetProperty("offset").GetInt32()));
        }
        if (path.Contains("formlist!")) return detail(path);
        throw new Exception("Unexpected mock request");
    });

static DateOnly RecentTuesday(DateOnly today) => today.AddDays(-(((int)today.DayOfWeek + 5) % 7));

static OvertimeRecord CalculateWorkday(AttendanceRecord day) =>
    new OvertimeCalculator().Calculate([day], new Dictionary<DateOnly, HolidayInfo>(), new AppSettings()).Single();

static async Task SiblingDelayRowsAsync()
{
    using var fixture = new Fixture();
    var day = RecentTuesday(fixture.Record.Date);
    var cache = await fixture.CreateAttendanceCacheAsync();
    var first = day.ToDateTime(new(9, 16));
    var last = day.ToDateTime(new(22, 58));
    await cache.SaveAsync([new() { Date = day, ClockIn = first.AddSeconds(33), ClockOut = last.AddSeconds(25),
        DelayedDeductionMinutes = 942, DelayedDeductions = [
            new("summary", first, last, 822) { DetailReviewed = true },
            new("meal", day.ToDateTime(new(19, 0)), day.ToDateTime(new(21, 0)), 120) { DetailReviewed = true }] }]);
    var legacy = CalculateWorkday((await cache.LoadAsync()).Single());
    Check(legacy.HasUnverifiedDelay && legacy.ActualDurationText == "1h58m" && legacy.MealAllowanceCount == 1,
        "A cached v1.3.30 full-shift sibling still swallowed the evening offline");
    var date = day.ToString("yyyy-MM-dd");
    var array = false;
    var amountOnSummary = false;
    using var handler = ApprovalHandler((flow, _) => flow == 49 ? new[] { Candidate(day, "sibling") } : Array.Empty<object>(),
        _ => array
            ? JsonResponse(new object[] {
                new { ID = "summary", SHIFTTERM = date, BEGINTIME = "09:16", ENDTIME = "22:58" },
                new { ID = "meal", SHIFTTERM = date, BEGINTIME = "19:00", ENDTIME = "21:00", AMOUNT = 120 },
                new { ID = "other", SHIFTTERM = date, BEGINTIME = "21:30", ENDTIME = "22:00" } })
            : JsonResponse(new { SHIFTTERM = date,
                summary = new { ID = "summary", BEGINTIME = "09:16", ENDTIME = "22:58", AMOUNT = amountOnSummary ? 822 : (int?)null },
                rows = new[] { new { ID = "meal", BEGINTIME = "19:00", ENDTIME = "21:00", AMOUNT = 120 } } }));
    using var client = fixture.CreateQhrClient(handler, cache);
    var actual = CalculateWorkday((await client.FetchAttendanceAsync(day, day)).Single());
    Check(!actual.HasUnverifiedDelay && actual.DelayDeductedHours == 2 && actual.ActualDurationText == "1h58m" && actual.MealAllowanceCount == 1,
        "Sibling summary swallowed overtime outside the approved period");
    amountOnSummary = true;
    var withAmount = CalculateWorkday((await client.FetchAttendanceAsync(day, day)).Single());
    Check(!withAmount.HasUnverifiedDelay && withAmount.DelayDeductedHours == 2 && withAmount.ActualDurationText == "1h58m",
        "An explicitly labelled full-shift summary was counted as an independent approval");
    array = true;
    await client.FetchAttendanceAsync(day, day);
    var saved = CalculateWorkday((await cache.LoadAsync()).Single(row => row.Date == day));
    Check(saved.DelayDeductedHours == 2.5 && saved.ActualDurationText == "1h28m" && saved.MealAllowanceCount == 1,
        "Root-array summary counted as a deduction or removed a separate legitimate detail");
}

static async Task SameRowDelayTimesAsync()
{
    var day = new DateOnly(2026, 11, 21);
    var first = day.ToDateTime(new(12, 17));
    var last = day.ToDateTime(new(20, 32));
    // Only the field layout and timings are needed. Never store a captured response in a fixture.
    foreach (var (from, to, verified) in new[]
    {
        ("2026-11-21T13:55:00", "2026-11-21T16:00:00", true),
        ("13:55", "16:00", true),
        ("", "16:00", false),
        ("13:55", "16:01", false)
    })
    {
        using var fixture = new Fixture();
        var cache = await fixture.CreateAttendanceCacheAsync();
        await cache.SaveAsync([new() { Date = day, ClockIn = first, ClockOut = last,
            DelayedDeductionMinutes = 125, DelayedDeductions = [
                new("same-row", first, last, 125) { DetailReviewed = true, PeerReviewed = true }] }]);
        var form = new
        {
            ID = "same-row", SHIFTTERM = "2026-11-21T00:00:00", AMOUNT = 125,
            BEGINTIME = "2026-11-21T12:17:00", ENDTIME = "2026-11-21T20:32:00",
            CARDBEGINTIME = from, CARDENDTIME = to,
            SCANBEGINTIME = "2026-11-21T06:00:00", SCANENDTIME = "2026-11-22T05:59:00",
            WORKBEGINTIME = "2026-11-21T09:00:00", WORKENDTIME = "2026-11-21T18:00:00"
        };
        var response = new { SW0600 = new
        {
            formData = new { AMOUNT = 0, SHIFTTERM = "", CARDBEGINTIME = "", CARDENDTIME = "" },
            formList = new[] { new { formData = form } }
        } };
        var readDetail = false;
        using var handler = ApprovalHandler((flow, _) => flow == 49 ? new[] { Candidate(day, "same-row") } : Array.Empty<object>(),
            _ => { readDetail = true; return JsonResponse(response); });
        using var online = fixture.CreateQhrClient(handler, cache);
        await online.FetchAttendanceAsync(fixture.Record.Date, fixture.Record.Date);
        Check(readDetail, "Pending November approval was not fetched");
        using var offline = fixture.CreateQhrClient(handler, cache, offlineOnly: true);
        var saved = (await offline.FetchAttendanceAsync(day, day)).Single();
        var actual = CalculateWorkday(saved);
        if (!verified)
        {
            Check(actual.UnverifiedDelayMinutes == 125 && actual.DelayDeductedHours == 0 &&
                  actual.ActualDurationText == "8h15m", "Incomplete or conflicting CARD times should stay pending");
            continue;
        }
        var entry = saved.DelayedDeductions.Single();
        Check(entry.Start == day.ToDateTime(new(13, 55)) && entry.End == day.ToDateTime(new(16, 0)) &&
              !actual.HasUnverifiedDelay && actual.DelayDeductedDurationText == "2h05m" &&
              actual.ActualDurationText == "6h10m" && actual.GrossOvertimePay == 185m &&
              actual.MealAllowanceCount == 1 && actual.MealAllowance == 20m && actual.Amount == 205m,
              $"Failed to cache the approved 13:55–16:00 interval: {actual.DelayDetailText}");
    }
}

static async Task MultiDayFailureAsync()
{
    using var fixture = new Fixture();
    var day = fixture.Record.Date;
    var cache = await fixture.CreateAttendanceCacheAsync();
    var revoked = false;
    using var handler = ApprovalHandler((flow, _) => flow != 49 || revoked ? Array.Empty<object>() :
        new[] { new { FLOWID = 49, STATUS = "完成", AUTHKEY = "multi", ABSTRACTS = $"日期 {day.AddDays(-1):yyyy-MM-dd} 至 {day:yyyy-MM-dd}" } },
        _ => new(HttpStatusCode.ServiceUnavailable));
    using var client = fixture.CreateQhrClient(handler, cache);
    await client.FetchAttendanceAsync(day, day);
    var saved = (await cache.LoadAsync()).Single(row => row.Date == day);
    Check(saved.DelaySyncIncomplete && saved.DelayedDeductionMinutes == 30 && saved.DelayedDeductions.Single().HasRange,
        "Failed multi-day approval incorrectly cleared day two or marked it verified");
    revoked = true;
    var refreshed = (await client.FetchAttendanceAsync(day, day)).Single();
    Check(!refreshed.DelaySyncIncomplete && refreshed.DelayedDeductions.Count == 0 && refreshed.DelayedDeductionMinutes == 0,
        "A complete list did not clear the revoked multi-day approval");
}

static async Task PartialLeaveAsync()
{
    using var fixture = new Fixture();
    var day = RecentTuesday(fixture.Record.Date);
    var cache = await fixture.CreateAttendanceCacheAsync();
    await cache.SaveAsync([new() { Date = day, ClockIn = day.ToDateTime(new(9, 0)), ClockOut = day.ToDateTime(new(23, 0)),
        LeaveHours = 3, LeaveEntries = [new() { Kind = LeaveKind.Personal, Hours = 2 }, new() { Kind = LeaveKind.Annual, Hours = 1 }] }]);
    var revoked = false;
    using var handler = ApprovalHandler((flow, _) => flow != 7 ? Array.Empty<object>() : revoked
            ? new[] { Candidate(day, "annual", 7) } : new[] { Candidate(day, "annual", 7), Candidate(day, "personal", 7) },
        path => path.EndsWith("!personal") ? new(HttpStatusCode.ServiceUnavailable) : JsonResponse(new {
            ID = "annual", LEAVETYPE = "年假", BEGINTIME = $"{day:yyyy-MM-dd} 09:00", ENDTIME = $"{day:yyyy-MM-dd} 10:00", AMOUNT = 1 }));
    using var client = fixture.CreateQhrClient(handler, cache);
    for (var attempt = 0; attempt < 2; attempt++)
    {
        await client.FetchAttendanceAsync(day, day);
        var saved = CalculateWorkday((await cache.LoadAsync()).Single(row => row.Date == day));
        Check(saved.PersonalLeaveHours == 2 && saved.AnnualLeaveHours == 1 && saved.GrossOvertimePay == 80 && saved.OvertimePay == 40,
            "Partial leave refresh lost personal leave or counted the annual leave twice");
    }
    revoked = true;
    var complete = CalculateWorkday((await client.FetchAttendanceAsync(day, day)).Single());
    Check(complete.PersonalLeaveHours == 0 && complete.AnnualLeaveHours == 1 && complete.OvertimePay == 80,
        "Full leave refresh failed to apply the confirmed personal leave revocation");
}

static async Task ApprovalReconciliationAsync()
{
    using var fixture = new Fixture();
    var today = fixture.Record.Date;
    var old = today.AddMonths(-3);
    var august = new DateOnly(2020, 8, 31); // Monday
    var cache = new EncryptedAttendanceCache(fixture.DirectoryPath, "reconciliation-test");
    await cache.SaveAsync([fixture.Record, new() { Date = old, DelayedDeductionMinutes = 120 },
        new() { Date = august }]);
    var phase = 0;
    var sawSecondPage = false;
    using var handler = ApprovalHandler((flow, offset) =>
    {
        if (flow == 7) return new[] { Candidate(august, "leave", 7) };
        if (phase == 1) return new { success = false, rows = Array.Empty<object>() };
        if (phase == 0) return new[] { Candidate(today, "night"), Candidate(old, "first"), Candidate(old, "broken") };
        var next = offset == 1;
        sawSecondPage |= next;
        return new { total = 2, rows = new[] { Candidate(old, next ? "second" : "first") } };
    }, path =>
    {
        if (path.EndsWith("!broken")) return new(HttpStatusCode.ServiceUnavailable);
        if (path.EndsWith("!night")) return JsonResponse(new { ID = "night", SHIFTTERM = today.ToString("yyyy-MM-dd"), BEGINTIME = "00:30", ENDTIME = "01:30" });
        if (path.EndsWith("!leave")) return JsonResponse(new { LEAVETYPE = "事假", BEGINTIME = "2020-08-31 14:00", ENDTIME = "2020-09-01 18:00", AMOUNT = 12 });
        if (path.EndsWith("!first") || path.EndsWith("!second"))
            return JsonResponse(new { ID = path, SHIFTTERM = old.ToString("yyyy-MM-dd"),
                BEGINTIME = path.EndsWith("!first") ? "20:00" : "21:00", ENDTIME = path.EndsWith("!first") ? "21:00" : "22:00" });
        throw new Exception("Unexpected mock request");
    });
    using var client = fixture.CreateQhrClient(handler, cache);
    var current = (await client.FetchAttendanceAsync(today, today)).Single();
    Check(current.DelayedDeductions.Single().TimeOnlyRange && !current.DelaySyncIncomplete, "Failed historical detail discarded a successful recent detail");
    var saved = (await cache.LoadAsync()).ToDictionary(item => item.Date);
    Check(saved[old].DelayedDeductionMinutes == 120 && saved[old].DelayedDeductions.Count == 1 &&
        saved[old].UnverifiedDelayMinutes == 60 && saved[old].DelaySyncIncomplete, "Partial backfill lost pending minutes");
    Check(saved[august].LeaveEntries.Single().Hours == 4 && saved[august.AddDays(1)].LeaveEntries.Single().Hours == 8, "Cross-month allocation was not 4h / 8h");
    phase = 1;
    current = (await client.FetchAttendanceAsync(today, today)).Single();
    Check(current.DelayedDeductions.Count == 1 && current.DelaySyncIncomplete, "Error wrapper cleared a cached approval");
    phase = 2;
    current = (await client.FetchAttendanceAsync(today, today)).Single();
    Check(current.DelayedDeductions.Count == 0 && current.DelayedDeductionMinutes == 0 && !current.DelaySyncIncomplete, "Confirmed revocation was not cleared");
    var historical = (await cache.LoadAsync()).Single(item => item.Date == old);
    Check(sawSecondPage && historical.DelayedDeductions.Count == 2 && historical.UnverifiedDelayMinutes == 0 && !historical.DelaySyncIncomplete, "Paginated retry did not resolve the historical balance");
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
        DelayedDeductions = [new("sample-range", DateTime.Today.AddHours(19), DateTime.Today.AddHours(19.5), 30) { DetailReviewed = true }],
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
