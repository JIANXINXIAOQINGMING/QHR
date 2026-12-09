using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QHR.Models;

namespace QHR.Services;

public sealed class QhrClient : IDisposable
{
    private const string AttendanceAuthKey = "G8_TRwtFegd0QeO2BfN6kg";
    private const string CardFormId = "220302";
    private const string AttendanceSummaryFormId = "220398";
    private const string WorkflowAuthKey = "EemqEmZ9Q66gX0E9WLPWww";
    private const string WorkflowTreeFormId = "290101";
    private const string WorkflowListFormId = "290104";
    private const string DelayedDeductionFlowId = "49";
    private const string LeaveApplicationFlowId = "7";
    private readonly HttpClient _httpClient;
    private readonly Uri _baseUri;
    private readonly string _token;
    private readonly EncryptedAttendanceCache? _attendanceCache;
    private readonly bool _offlineOnly;
    private readonly HashSet<DateOnly> _monthsFetchedThisSession = [];
    private string _cookieHeader = string.Empty;

    public QhrClient(
        string baseUrl,
        string token,
        EncryptedAttendanceCache? attendanceCache = null,
        bool offlineOnly = false)
        : this(baseUrl, token, attendanceCache, offlineOnly, CreateHttpClient())
    {
    }

    internal QhrClient(
        string baseUrl,
        string token,
        EncryptedAttendanceCache? attendanceCache,
        bool offlineOnly,
        HttpClient httpClient)
    {
        _baseUri = new Uri(baseUrl.TrimEnd('/') + "/");
        _token = NormalizeToken(token);
        _attendanceCache = attendanceCache;
        _offlineOnly = offlineOnly;
        _httpClient = httpClient;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
    }

    public bool IsLoggedIn => _cookieHeader.Length > 0;
    public bool IsOfflineMode => _offlineOnly;
    public string LastCacheStatus { get; private set; } = "本地加密档案尚无数据";

    public async Task<AttendanceRecord> SetHolidayWeekendRateAsync(
        DateOnly date, bool useWeekendRate, CancellationToken cancellationToken = default)
    {
        if (_attendanceCache is null) throw new InvalidOperationException("无法保存：当前账号没有本地考勤档案。");
        var records = await _attendanceCache.UpdateAsync(current =>
        {
            if (!current.Any(item => item.Date == date))
                throw new InvalidOperationException("本地未保存当天的考勤记录，请先刷新考勤后重试。");
            return current.Select(item => item.Date == date
                ? item with { HolidayUsesWeekendRate = useWeekendRate } : item).ToArray();
        }, cancellationToken);
        return records.Single(item => item.Date == date);
    }

    public async Task<(IReadOnlyList<AttendanceRecord> Records, bool HasAllRequestedMonths)> LoadCachedAttendanceAsync(
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_attendanceCache is null) return (Array.Empty<AttendanceRecord>(), false);
        try
        {
            var cachedRecords = await _attendanceCache.LoadAsync(cancellationToken);
            var requestedMonths = EnumerateMonths(startDate, endDate);
            bool HasMonth(DateOnly month) => _monthsFetchedThisSession.Contains(month) || cachedRecords.Any(item =>
                item.Date.Year == month.Year && item.Date.Month == month.Month);
            var result = cachedRecords
                .Where(item => item.Date >= startDate && item.Date <= endDate)
                .OrderBy(item => item.Date)
                .ToArray();
            var hasAllRequestedMonths = requestedMonths.All(HasMonth);
            LastCacheStatus = cachedRecords.Count > 0
                ? $"本地加密档案 {cachedRecords.Count} 天"
                : "本地加密档案尚无数据";
            return (result, hasAllRequestedMonths);
        }
        catch (Exception ex) when (!NetworkFailure.IsCallerCancellation(ex, cancellationToken))
        {
            LastCacheStatus = "本地加密档案读取失败";
            return (Array.Empty<AttendanceRecord>(), false);
        }
    }

    public async Task LoginAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_token))
        {
            throw new InvalidOperationException("QHR token 为空");
        }

        var baseCookie = $"quectel_token={_token}; quectel_lang=cn; MCLGID=1";
        using var initialRequest = CreateRequest(HttpMethod.Get, new Uri(_baseUri, "portal/custom"), baseCookie);
        using var initialResponse = await _httpClient.SendAsync(initialRequest, cancellationToken);
        var location = initialResponse.Headers.Location;
        if (location is null)
        {
            var body = await initialResponse.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"QHR 未返回 SSO 跳转地址：{Shorten(body)}");
        }

        if (!location.IsAbsoluteUri)
        {
            location = new Uri(_baseUri, location);
        }

        var postUri = new UriBuilder(_baseUri) { Query = location.Query.TrimStart('?') }.Uri;
        using var postRequest = CreateRequest(HttpMethod.Post, postUri, baseCookie);
        postRequest.Headers.Referrer = location;
        postRequest.Headers.TryAddWithoutValidation("Origin", _baseUri.GetLeftPart(UriPartial.Authority));
        postRequest.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["tk"] = _token,
            ["quectel_token"] = _token,
            ["lang"] = "cn",
            ["t"] = DateTimeOffset.Now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
        });

        using var postResponse = await _httpClient.SendAsync(postRequest, cancellationToken);
        var mchrid = ReadCookie(postResponse, "MCHRID");
        if (string.IsNullOrWhiteSpace(mchrid) && IsRedirect(postResponse.StatusCode))
        {
            mchrid = await FollowForCookieAsync(postResponse, baseCookie, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(mchrid))
        {
            var body = await postResponse.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"QHR 登录未返回 MCHRID：{Shorten(body)}");
        }

        _cookieHeader = $"MCHRID={mchrid}; MCLGID=1; quectel_token={_token}; quectel_lang=cn";
    }

    public async Task<IReadOnlyList<AttendanceRecord>> FetchAttendanceAsync(
        DateOnly startDate,
        DateOnly endDate,
        IProgress<string>? progress = null,
        bool refreshRecentMonths = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (endDate < startDate) throw new ArgumentException("结束日期不能早于开始日期");

        IReadOnlyList<AttendanceRecord> cachedRecords = Array.Empty<AttendanceRecord>();
        if (_attendanceCache is not null)
        {
            try
            {
                cachedRecords = await _attendanceCache.LoadAsync(cancellationToken);
                LastCacheStatus = cachedRecords.Count > 0
                    ? $"本地加密档案 {cachedRecords.Count} 天"
                    : "本地加密档案尚无数据";
            }
            catch (Exception ex) when (!NetworkFailure.IsCallerCancellation(ex, cancellationToken))
            {
                LastCacheStatus = "本地加密档案读取失败";
            }
        }

        if (_offlineOnly)
        {
            var localResult = cachedRecords
                .Where(item => item.Date >= startDate && item.Date <= endDate)
                .OrderBy(item => item.Date)
                .ToArray();
            LastCacheStatus = $"离线模式 · 本地加密档案 {localResult.Length} 天";
            progress?.Report(LastCacheStatus);
            return localResult;
        }

        var rawRecords = new List<CardLog>();
        var summaryRecords = new List<AttendanceSummary>();
        var onlineMonths = new List<DateOnly>();
        try
        {
            var currentMonth = new DateOnly(DateTime.Today.Year, DateTime.Today.Month, 1);
            var previousMonth = currentMonth.AddMonths(-1);
            var requestedStartMonth = new DateOnly(startDate.Year, startDate.Month, 1);
            var requestedEndMonth = new DateOnly(endDate.Year, endDate.Month, 1);
            var month = refreshRecentMonths && requestedStartMonth > previousMonth
                ? previousMonth
                : requestedStartMonth;
            var endMonth = refreshRecentMonths && requestedEndMonth < currentMonth
                ? currentMonth
                : requestedEndMonth;
            while (month <= endMonth)
            {
                var hasEncryptedMonth = cachedRecords.Any(item =>
                    item.Date.Year == month.Year && item.Date.Month == month.Month);
                if (month > currentMonth)
                {
                    progress?.Report($"{month:yyyy 年 MM 月} 尚未发生，已跳过");
                    month = month.AddMonths(1);
                    continue;
                }
                if ((!refreshRecentMonths || month < previousMonth) &&
                    (hasEncryptedMonth || _monthsFetchedThisSession.Contains(month)))
                {
                    progress?.Report($"正在使用 {month:yyyy 年 MM 月} 本地加密历史档案…");
                    month = month.AddMonths(1);
                    continue;
                }
                progress?.Report(month < previousMonth
                    ? $"{month:yyyy 年 MM 月} 本地无数据，正在尝试从 QHR 补取…"
                    : $"正在联网更新 {month:yyyy 年 MM 月} 打卡与考勤汇总…");
                // 同一运行会话内，同一个月无论成功、返回空或失败都只自动尝试一次；
                // 用户仍可通过头像菜单的主动刷新重新尝试本月和上月。
                _monthsFetchedThisSession.Add(month);
                if (!IsLoggedIn) await LoginAsync(cancellationToken);
                var cardsTask = FetchCardMonthAsync(month, cancellationToken);
                var summaryTask = FetchAttendanceSummaryMonthAsync(month, cancellationToken);
                await Task.WhenAll(cardsTask, summaryTask);
                rawRecords.AddRange(await cardsTask);
                summaryRecords.AddRange(await summaryTask);
                onlineMonths.Add(month);
                month = month.AddMonths(1);
            }
        }

        catch (Exception ex) when (!NetworkFailure.IsCallerCancellation(ex, cancellationToken))
        {
            var fallback = cachedRecords
                .Where(item => item.Date >= startDate && item.Date <= endDate)
                .OrderBy(item => item.Date)
                .ToArray();
            var reason = NetworkFailure.GetMessage(ex, "QHR");
            if (fallback.Length == 0)
            {
                LastCacheStatus = $"{reason} 所选月份无可用本地考勤记录";
                throw new InvalidOperationException(
                    $"{reason}\n本机没有所选月份的考勤缓存，请恢复网络后刷新数据。", ex);
            }
            LastCacheStatus = $"{reason} 已使用本地加密档案 {fallback.Length} 天";
            progress?.Report(LastCacheStatus);
            return fallback;
        }

        if (onlineMonths.Count == 0)
        {
            var localResult = cachedRecords
                .Where(item => item.Date >= startDate && item.Date <= endDate)
                .OrderBy(item => item.Date)
                .ToArray();
            LastCacheStatus = $"本地加密档案 {localResult.Length} 天（未联网）";
            progress?.Report(LastCacheStatus);
            return localResult;
        }

        var cardsByDate = rawRecords
            .GroupBy(item => item.ShiftDate)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => item.CardTime).OrderBy(value => value).ToArray());
        var summaryByDate = summaryRecords
            .GroupBy(item => item.Date)
            .ToDictionary(group => group.Key, group => group.Last());
        DelaySyncResult delaySync;
        IReadOnlyDictionary<DateOnly, IReadOnlyList<LeaveEntry>> approvedLeavesByDate;
        var approvalCurrentMonth = new DateOnly(DateTime.Today.Year, DateTime.Today.Month, 1);
        var approvalOnlineStart = refreshRecentMonths
            ? approvalCurrentMonth.AddMonths(-1)
            : onlineMonths.Min();
        var approvalOnlineEnd = refreshRecentMonths
            ? DateOnly.FromDateTime(DateTime.Today)
            : EndOfMonth(onlineMonths.Max()) < DateOnly.FromDateTime(DateTime.Today)
                ? EndOfMonth(onlineMonths.Max())
                : DateOnly.FromDateTime(DateTime.Today);
        var needsHistoricalLeaveBackfill = _attendanceCache?.NeedsLeaveApprovalBackfill == true &&
                                           cachedRecords.Count > 0;
        var leaveSyncStart = needsHistoricalLeaveBackfill
            ? cachedRecords.Min(item => item.Date)
            : approvalOnlineStart;
        var leaveApprovalSyncSucceeded = false;
        var syncWarnings = new List<string>();
        var approvalRangeText = refreshRecentMonths
            ? "本月与上月"
            : $"{approvalOnlineStart:yyyy-MM} 至 {approvalOnlineEnd:yyyy-MM}";
        var pendingDates = cachedRecords.Where(item => item.UnverifiedDelayMinutes > 0.0001 || item.DelaySyncIncomplete)
            .Select(item => item.Date).ToHashSet();
        bool InOnlineRange(DateOnly date) => date >= approvalOnlineStart && date <= approvalOnlineEnd;
        // QHR 可能已清理旧审批。查询历史用于补充，不能因服务器不再返回就抹除本地档案。
        bool IsRecent(DateOnly date) => InOnlineRange(date) && date >= approvalCurrentMonth.AddMonths(-1);
        bool IsRequested(DateOnly date) => InOnlineRange(date) || pendingDates.Contains(date);
        try
        {
            progress?.Report(pendingDates.Count == 0 ? $"正在读取 {approvalRangeText} 已完成的延时工时抵扣申请…" :
                "正在核对延时工时抵扣，并补齐本地档案缺少的起止时间…");
            delaySync = await FetchDelayedDeductionsAsync(
                approvalOnlineStart,
                approvalOnlineEnd,
                pendingDates,
                cancellationToken);
            if (!delaySync.CompleteList || delaySync.Failures.Count > 0)
                syncWarnings.Add("延时审批未全部核实：成功的记录已更新，其余保留缓存待重试");
        }
        catch (Exception ex) when (!NetworkFailure.IsCallerCancellation(ex, cancellationToken))
        {
            delaySync = new(new Dictionary<DateOnly, DelayedDeductionEntry[]>(), false, []);
            var warning = $"{NetworkFailure.GetMessage(ex, "延时工时接口")} 保留已有本地扣减记录，恢复网络后可再次刷新";
            syncWarnings.Add(warning);
            progress?.Report(warning);
        }
        try
        {
            progress?.Report(needsHistoricalLeaveBackfill
                ? "正在一次性补齐本地历史请假审批档案…"
                : $"正在读取 {approvalRangeText} 已完成的请假申请…");
            var approvedLeaveResult = await FetchApprovedLeavesByDateAsync(
                leaveSyncStart,
                approvalOnlineEnd,
                cancellationToken);
            approvedLeavesByDate = approvedLeaveResult.LeavesByDate;
            leaveApprovalSyncSucceeded = approvedLeaveResult.BackfillComplete;
            if (!leaveApprovalSyncSucceeded)
                syncWarnings.Add("请假审批未全部核实：保留已有请假记录，待下次刷新核对");
        }
        catch (Exception ex) when (!NetworkFailure.IsCallerCancellation(ex, cancellationToken))
        {
            // 单个审批流偶发不可用时不影响其他数据源，历史请假随后由加密档案补回。
            approvedLeavesByDate = new Dictionary<DateOnly, IReadOnlyList<LeaveEntry>>();
            var warning = $"{NetworkFailure.GetMessage(ex, "请假申请接口")} 保留已有本地请假记录，恢复网络后可再次刷新";
            syncWarnings.Add(warning);
            progress?.Report(warning);
        }
        var today = DateOnly.FromDateTime(DateTime.Today);

        var freshRecords = cardsByDate.Keys
            .Concat(summaryByDate.Keys)
            .Concat(delaySync.Entries.Keys)
            .Concat(cachedRecords.Where(item => IsRequested(item.Date)).Select(item => item.Date))
            .Concat(approvedLeavesByDate.Keys)
            .Distinct()
            .OrderBy(date => date)
            .Select(date =>
            {
                var times = cardsByDate.GetValueOrDefault(date) ?? Array.Empty<DateTime>();
                var summary = summaryByDate.GetValueOrDefault(date);
                var leaveEntries = approvedLeavesByDate.GetValueOrDefault(date) ?? Array.Empty<LeaveEntry>();
                var delays = delaySync.Entries.GetValueOrDefault(date) ?? [];
                var approvedLeaveHours = leaveEntries.Sum(item => Math.Max(0, item.Hours));
                return new AttendanceRecord
                {
                    Date = date,
                    ClockIn = times.Length > 0 ? times[0] : null,
                    ClockOut = times.Length > 0 ? times[^1] : null,
                    CardTimes = times,
                    // QHR 当天尚未结算时会临时返回整日缺勤，避免把今天误判成请假。
                    // 请假审批流比月度考勤汇总更及时；取较大值可避免同一请假重复抵扣。
                    // 当天的月度汇总可能临时返回整日缺勤，只忽略汇总值；已完成审批仍按实际日期保留。
                    LeaveHours = Math.Max(
                        date < today ? Math.Max(0, summary?.LeaveHours ?? 0) : 0,
                        approvedLeaveHours),
                    LeaveEntries = leaveEntries,
                    DelayedDeductionMinutes = delays.Sum(item => item.Minutes),
                    DelayedDeductions = delays,
                    DelaySyncIncomplete = IsRequested(date) && !delaySync.IsCompleteFor(date),
                    QhrMealAllowanceCount = Math.Max(0, summary?.MealAllowanceCount ?? 0),
                    ShiftName = summary?.ShiftName ?? string.Empty
                };
            })
            .ToArray();

        IReadOnlyList<AttendanceRecord> Merge(IReadOnlyList<AttendanceRecord> current) =>
            MergeAttendanceRecords(current, freshRecords, date => IsRecent(date) && delaySync.IsCompleteFor(date),
                IsRequested, IsRecent, leaveApprovalSyncSucceeded, summaryByDate.ContainsKey);
        IReadOnlyList<AttendanceRecord> mergedRecords;
        if (_attendanceCache is not null)
        {
            progress?.Report("正在加密保存本地考勤档案…");
            try
            {
                mergedRecords = await _attendanceCache.UpdateAsync(Merge, cancellationToken);
                if (leaveApprovalSyncSucceeded)
                {
                    try
                    {
                        await _attendanceCache.MarkLeaveApprovalBackfillCompletedAsync(cancellationToken);
                    }
                    catch (Exception ex) when (!NetworkFailure.IsCallerCancellation(ex, cancellationToken))
                    {
                        // 标记失败只会导致下次再次核对历史请假，不影响已经保存的加密考勤档案。
                    }
                }
                LastCacheStatus = $"本地加密已保存 {mergedRecords.Count} 天";
            }
            catch (Exception ex) when (!NetworkFailure.IsCallerCancellation(ex, cancellationToken))
            {
                mergedRecords = Merge(cachedRecords);
                LastCacheStatus = "本地加密保存失败";
            }
        }
        else mergedRecords = Merge(cachedRecords);

        if (syncWarnings.Count > 0)
            LastCacheStatus = $"{LastCacheStatus} · {string.Join("；", syncWarnings)}";

        return mergedRecords
            .Where(item => item.Date >= startDate && item.Date <= endDate)
            .OrderBy(item => item.Date)
            .ToArray();
    }

    private static IReadOnlyList<DateOnly> EnumerateMonths(DateOnly startDate, DateOnly endDate)
    {
        var months = new List<DateOnly>();
        var month = new DateOnly(startDate.Year, startDate.Month, 1);
        var endMonth = new DateOnly(endDate.Year, endDate.Month, 1);
        while (month <= endMonth)
        {
            months.Add(month);
            month = month.AddMonths(1);
        }
        return months;
    }

    private static DateOnly EndOfMonth(DateOnly month) =>
        new(month.Year, month.Month, DateTime.DaysInMonth(month.Year, month.Month));

    private static IReadOnlyList<AttendanceRecord> MergeAttendanceRecords(
        IEnumerable<AttendanceRecord> cachedRecords,
        IEnumerable<AttendanceRecord> freshRecords,
        Func<DateOnly, bool> replaceDelays,
        Func<DateOnly, bool> requested,
        Func<DateOnly, bool> isRecent,
        bool leaveSyncComplete,
        Func<DateOnly, bool> hasSummary)
    {
        var merged = cachedRecords
            .GroupBy(item => item.Date)
            .ToDictionary(group => group.Key, group => group.Last());
        foreach (var fresh in freshRecords)
        {
            if (!merged.TryGetValue(fresh.Date, out var cached))
            {
                merged[fresh.Date] = fresh;
                continue;
            }

            var cardTimes = fresh.CardTimes.Count > 0
                ? fresh.CardTimes.OrderBy(item => item).ToArray()
                : cached.CardTimes.OrderBy(item => item).ToArray();
            var leaveEntries = leaveSyncComplete
                ? (fresh.LeaveEntries.Count > 0 || isRecent(fresh.Date) ? fresh.LeaveEntries : cached.LeaveEntries)
                : MergePartialLeaves(cached.LeaveEntries, fresh.LeaveEntries);
            // 仅刷新审批时，不能把未重读的考勤汇总缺勤当作 0。
            var cachedReported = cached.LeaveHours > cached.LeaveEntries.Sum(item => item.Hours) + 0.0001
                ? cached.LeaveHours : 0;
            var leaveHours = Math.Max(leaveEntries.Sum(item => item.Hours),
                hasSummary(fresh.Date) ? fresh.LeaveHours : Math.Max(cachedReported, fresh.LeaveHours));
            var authoritative = replaceDelays(fresh.Date);
            var incoming = fresh.DelayedDeductions;
            var refreshed = incoming.Select(item => item.RecordId).ToHashSet(StringComparer.Ordinal);
            var reparsed = requested(fresh.Date) && !fresh.DelaySyncIncomplete && incoming.Count > 0;
            bool Obsolete(DelayedDeductionEntry entry) =>
                !entry.DetailReviewed && entry.Start.HasValue && entry.End > entry.Start;
            // A corrected detail can have a different ID from the obsolete envelope.
            // An old, unrelated approval can already have disappeared from historical
            // QHR data. Retain it as pending unless the returned detail explains it.
            var keep = cached.DelayedDeductions.Where(old => !refreshed.Contains(old.RecordId) &&
                !(reparsed && Obsolete(old) && incoming.Any(row => row.Start >= old.Start && row.End <= old.End)));
            var delays = MergeDelayedDeductions(authoritative ? incoming : keep.Concat(incoming));
            var total = delays.Sum(item => item.Minutes);
            // 没有行 ID 的历史分钟无法映射到具体申请。只补回部分时保留差额，不能假定撤销。
            var unmapped = Math.Max(0, cached.DelayedDeductionMinutes - cached.DelayedDeductions.Sum(row => row.Minutes));
            if (unmapped > 0 && (!authoritative || delays.Length > 0))
            {
                // The old envelope may have invented its own minute total. Do not carry
                // that total forward as an additional minute-only deduction after repair.
                var oldIds = cached.DelayedDeductions.Select(row => row.RecordId).ToHashSet(StringComparer.Ordinal);
                total = Math.Max(total, unmapped + delays.Where(row => oldIds.Contains(row.RecordId)).Sum(row => row.Minutes));
            }
            merged[fresh.Date] = new AttendanceRecord
            {
                Date = fresh.Date,
                HolidayUsesWeekendRate = cached.HolidayUsesWeekendRate,
                ClockIn = cardTimes.Length > 0 ? cardTimes[0] : fresh.ClockIn ?? cached.ClockIn,
                ClockOut = cardTimes.Length > 0 ? cardTimes[^1] : fresh.ClockOut ?? cached.ClockOut,
                CardTimes = cardTimes,
                LeaveHours = Math.Max(0, leaveHours),
                LeaveEntries = leaveEntries.ToArray(),
                DelayedDeductionMinutes = total,
                DelayedDeductions = delays,
                DelaySyncIncomplete = requested(fresh.Date) ? fresh.DelaySyncIncomplete : cached.DelaySyncIncomplete,
                QhrMealAllowanceCount = fresh.QhrMealAllowanceCount > 0
                    ? fresh.QhrMealAllowanceCount
                    : cached.QhrMealAllowanceCount,
                ShiftName = !string.IsNullOrWhiteSpace(fresh.ShiftName)
                    ? fresh.ShiftName
                    : cached.ShiftName
            };
        }

        return merged.Values.OrderBy(item => item.Date).ToArray();
    }

    private static IReadOnlyList<LeaveEntry> MergePartialLeaves(
        IReadOnlyList<LeaveEntry> cached, IReadOnlyList<LeaveEntry> fresh)
    {
        if (fresh.Count == 0) return cached;
        if (cached.Count == 0) return fresh;
        // 档案按日、类型汇总，没有单笔审批 ID。部分刷新只能确认下限：
        // 不能用残缺的小计覆盖已核实的时数，也不能将两次快照相加。
        var result = new List<LeaveEntry>();
        foreach (var kind in new[] { LeaveKind.Personal, LeaveKind.Annual })
        {
            var previous = cached.Where(entry => entry.Kind == kind).ToArray();
            var incoming = fresh.Where(entry => entry.Kind == kind).ToArray();
            result.AddRange(incoming.Sum(entry => entry.Hours) >= previous.Sum(entry => entry.Hours)
                ? incoming : previous);
        }
        // 未分类记录可能正是上述已核实的请假，只保留总时长中尚未解释的部分。
        var unknown = Math.Max(cached.Sum(entry => entry.Hours), fresh.Sum(entry => entry.Hours))
            - result.Sum(entry => entry.Hours);
        if (unknown > 0.0001) result.Add(new LeaveEntry { Kind = LeaveKind.Unknown, Hours = unknown });
        return result;
    }

    private static DelayedDeductionEntry[] MergeDelayedDeductions(IEnumerable<DelayedDeductionEntry> entries) =>
        entries.GroupBy(item => item.RecordId, StringComparer.Ordinal)
            .Select(group => group.LastOrDefault(item => item.HasRange) ?? group.Last())
            .OrderBy(item => item.Start).ThenBy(item => item.RecordId, StringComparer.Ordinal).ToArray();

    private sealed record DelayDateRange(DateOnly Start, DateOnly End)
    {
        public bool Contains(DateOnly date) => Start <= date && date <= End;
    }

    private sealed record DelaySyncResult(IReadOnlyDictionary<DateOnly, DelayedDeductionEntry[]> Entries,
        bool CompleteList, IReadOnlyList<DelayDateRange?> Failures)
    {
        public bool IsCompleteFor(DateOnly date) =>
            CompleteList && !Failures.Any(range => range is null || range.Contains(date));
    }

    private async Task<DelaySyncResult> FetchDelayedDeductionsAsync(
        DateOnly startDate,
        DateOnly endDate,
        IReadOnlySet<DateOnly> pendingDates,
        CancellationToken cancellationToken)
    {
        var treePayload = JsonSerializer.Serialize(new
        {
            appParam = new { TREEID = 49 },
            appFnKey = "SW0101",
            formData = new { }
        });
        var treePath = $"ajax/function/atree!{WorkflowAuthKey}.{WorkflowTreeFormId}";
        var treeBody = await PostJsonAsync(treePath, treePayload, true, cancellationToken);
        JsonElement delayFlowNode;
        using (var treeDocument = JsonDocument.Parse(treeBody))
        {
            if (!TryFindDelayedFlowNode(treeDocument.RootElement, out delayFlowNode))
            {
                throw new InvalidOperationException("QHR 未返回延时工时扣减流程节点");
            }
        }

        var candidates = new List<DelayedApprovalCandidate>();
        var completeList = await ReadWorkflowPagesAsync(49, delayFlowNode,
            root => CollectDelayedApprovalCandidates(root, candidates), cancellationToken);

        bool IsRequested(DateOnly date) => date >= startDate && date <= endDate || pendingDates.Contains(date);
        var relevantCandidates = candidates
            .Where(item => item.DateHint is not { } range ||
                (range.Start <= endDate && range.End >= startDate) || pendingDates.Any(range.Contains))
            .DistinctBy(item => item.AuthKey).ToArray();
        using var gate = new SemaphoreSlim(4, 4);
        var details = await Task.WhenAll(relevantCandidates.Select(async candidate =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var rows = await FetchDelayedDeductionDetailAsync(candidate.AuthKey, cancellationToken);
                return (Rows: rows, Failed: rows.Count == 0, candidate.DateHint);
            }
            catch (Exception ex) when (!NetworkFailure.IsCallerCancellation(ex, cancellationToken))
            {
                return (Rows: (IReadOnlyList<DelayedDeduction>)[], Failed: true, candidate.DateHint);
            }
            finally { gate.Release(); }
        }));
        return new(details.SelectMany(item => item.Rows).Where(item => IsRequested(item.Date))
            .GroupBy(item => item.Date).ToDictionary(group => group.Key,
                group => MergeDelayedDeductions(group.Select(item => item.Entry))),
            completeList, details.Where(item => item.Failed).Select(item => item.DateHint).Distinct().ToArray());
    }

    private async Task<bool> ReadWorkflowPagesAsync(int treeId, JsonElement node, Action<JsonElement> collect,
        CancellationToken cancellationToken)
    {
        const int pageSize = 500;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var offset = 0; ; )
        {
            var listPayload = JsonSerializer.Serialize(new
            {
                searchcols = string.Empty,
                order = "desc",
                limit = pageSize,
                offset,
                total = 0,
                editType = 0,
                form = new
                {
                    appParam = new { TREEID = treeId },
                    appFnKey = "SW0104",
                    formData = new
                    {
                        SW0101 = new
                        {
                            fnparam = new { },
                            data = new[] { node },
                            old = Array.Empty<object>(),
                            bnparam = new { }
                        }
                    }
                }
            });
            var listPath = $"ajax/function/glist!{WorkflowAuthKey}.{WorkflowListFormId}";
            try
            {
                using var doc = JsonDocument.Parse(await PostJsonAsync(listPath, listPayload, true, cancellationToken));
                var root = doc.RootElement;
                if (!TryReadWorkflowPage(root, out var rows, out var total))
                {
                    collect(root); // 未知包装可以提取有效行，但不能据此清空缓存。
                    return false;
                }
                var count = rows.GetArrayLength();
                if (count == 0) return total is null || offset >= total;
                if (!seen.Add(rows.GetRawText())) return false;
                collect(rows);
                if (rows.EnumerateArray().Any(row => row.ValueKind != JsonValueKind.Object ||
                    !HasProperty(row, "FLOWID") || !TryGetString(row, "STATUS", out var status) ||
                    IsCompletedStatus(status) && !TryGetString(row, "AUTHKEY", out _))) return false;
                offset += count;
                if (total is int size ? offset >= size : count < pageSize) return true;
            }
            catch (Exception ex) when (offset > 0 && !NetworkFailure.IsCallerCancellation(ex, cancellationToken))
            {
                return false; // 已完成的页仍可使用。
            }
        }
    }

    private static bool TryReadWorkflowPage(JsonElement root, out JsonElement rows, out int? total)
    {
        rows = root;
        total = null;
        if (root.ValueKind == JsonValueKind.Array) return true;
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (TryGetProperty(root, "success", out var success) && string.Equals(success.ToString(), "false", StringComparison.OrdinalIgnoreCase)) return false;
        if ((TryGetDouble(root, "total", out var size) || TryGetDouble(root, "totalCount", out size)) &&
            size >= 0 && size <= int.MaxValue) total = (int)size;
        foreach (var name in new[] { "rows", "list", "items", "records", "data", "result" })
        {
            if (!TryGetProperty(root, name, out var child) || !TryReadWorkflowPage(child, out rows, out var nestedTotal)) continue;
            total ??= nestedTotal;
            return true;
        }
        return false;
    }

    private async Task<ApprovedLeaveFetchResult> FetchApprovedLeavesByDateAsync(
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken)
    {
        var treePayload = JsonSerializer.Serialize(new
        {
            appParam = new { TREEID = 7 },
            appFnKey = "SW0101",
            formData = new { }
        });
        var treePath = $"ajax/function/atree!{WorkflowAuthKey}.{WorkflowTreeFormId}";
        var treeBody = await PostJsonAsync(treePath, treePayload, true, cancellationToken);
        JsonElement leaveFlowNode;
        using (var treeDocument = JsonDocument.Parse(treeBody))
        {
            if (!TryFindWorkflowNode(treeDocument.RootElement, LeaveApplicationFlowId, out leaveFlowNode))
            {
                throw new InvalidOperationException("QHR 未返回请假申请流程节点");
            }
        }

        var candidates = new List<WorkflowApprovalCandidate>();
        var completeList = await ReadWorkflowPagesAsync(7, leaveFlowNode,
            root => CollectWorkflowApprovalCandidates(root, LeaveApplicationFlowId, candidates), cancellationToken);

        var relevantCandidates = candidates
            .Where(item => item.DateHint is null ||
                           item.DateHint.Value >= startDate.AddMonths(-1) &&
                           item.DateHint.Value <= endDate)
            .GroupBy(item => item.AuthKey, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        using var gate = new SemaphoreSlim(4, 4);
        var detailTasks = relevantCandidates.Select(async candidate =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var details = await FetchApprovedLeaveDetailAsync(candidate.AuthKey, cancellationToken);
                if (details.Count > 0)
                {
                    var normalizedDetails = details
                        .Select(item => item.Kind == LeaveKind.Unknown && candidate.KindHint != LeaveKind.Unknown
                            ? item with { Kind = candidate.KindHint, TypeName = candidate.TypeNameHint }
                            : item)
                        .ToArray();
                    return new ApprovedLeaveCandidateResult(
                        normalizedDetails,
                        normalizedDetails.Any(item => item.Kind == LeaveKind.Unknown));
                }
            }
            catch (Exception ex) when (!NetworkFailure.IsCallerCancellation(ex, cancellationToken))
            {
                // 单条详情失败时保留列表页提示，未知类型只展示、不抵扣，避免误扣加班费。
            }
            finally
            {
                gate.Release();
            }
            // 列表页日期可能是申请日期，不拿它冒充实际请假日期；等待下次详情同步或使用本地档案。
            return new ApprovedLeaveCandidateResult([], true);
        }).ToArray();
        var detailResults = await Task.WhenAll(detailTasks);

        var leavesByDate = detailResults
            .SelectMany(item => item.Leaves)
            .Where(item => item.Date >= startDate && item.Date <= endDate && item.Hours > 0)
            .GroupBy(item => item.Date)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<LeaveEntry>)group
                    .GroupBy(item => string.IsNullOrWhiteSpace(item.RecordId)
                        ? $"{item.Date:yyyy-MM-dd}:{item.Kind}:{item.Hours:0.####}"
                        : item.RecordId,
                        StringComparer.Ordinal)
                    .Select(item => item.First())
                    .GroupBy(item => new { item.Kind, item.TypeName })
                    .Select(items => new LeaveEntry
                    {
                        Kind = items.Key.Kind,
                        SourceTypeName = items.Key.TypeName,
                        Hours = Math.Round(items.Sum(item => item.Hours), 4,
                            MidpointRounding.AwayFromZero)
                    })
                    .OrderBy(item => item.Kind)
                    .ToArray());
        return new ApprovedLeaveFetchResult(
            leavesByDate,
            completeList && detailResults.All(item => !item.HadUnresolvedType));
    }

    private async Task<IReadOnlyList<ApprovedLeave>> FetchApprovedLeaveDetailAsync(
        string authKey,
        CancellationToken cancellationToken)
    {
        if (!Regex.IsMatch(authKey, "^[A-Za-z0-9_-]+$"))
        {
            throw new InvalidOperationException("QHR 请假详情键格式无效");
        }

        var payload = JsonSerializer.Serialize(new
        {
            formData = new { },
            bizData = new { },
            bizFnKey = (string?)null,
            comments = (string?)null,
            fileIds = (string?)null,
            signData = (string?)null,
            receivers = (string?)null,
            freeNode = (string?)null
        });
        var body = await PostJsonAsync(
            $"ajax/flowform/formlist!{authKey}",
            payload,
            true,
            cancellationToken);
        using var document = JsonDocument.Parse(body);
        var result = new List<ApprovedLeave>();
        CollectApprovedLeaves(document.RootElement, result);
        return result;
    }

    private async Task<IReadOnlyList<DelayedDeduction>> FetchDelayedDeductionDetailAsync(
        string authKey,
        CancellationToken cancellationToken)
    {
        if (!Regex.IsMatch(authKey, "^[A-Za-z0-9_-]+$"))
        {
            throw new InvalidOperationException("QHR 延时工时详情键格式无效");
        }

        var payload = JsonSerializer.Serialize(new
        {
            formData = new { },
            bizData = new { },
            bizFnKey = (string?)null,
            comments = (string?)null,
            fileIds = (string?)null,
            signData = (string?)null,
            receivers = (string?)null,
            freeNode = (string?)null
        });
        var body = await PostJsonAsync(
            $"ajax/flowform/formlist!{authKey}",
            payload,
            true,
            cancellationToken);
        using var document = JsonDocument.Parse(body);
        var result = new List<DelayedDeduction>();
        CollectDelayedDeductions(document.RootElement, authKey, result);
        return result;
    }

    private static bool TryFindDelayedFlowNode(JsonElement element, out JsonElement nodeData)
        => TryFindWorkflowNode(element, DelayedDeductionFlowId, out nodeData);

    private static bool TryFindWorkflowNode(
        JsonElement element,
        string flowId,
        out JsonElement nodeData)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryGetString(element, "id", out var id) && id == flowId &&
                TryGetProperty(element, "data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                nodeData = data.Clone();
                return true;
            }

            foreach (var property in element.EnumerateObject())
            {
                if (TryFindWorkflowNode(property.Value, flowId, out nodeData)) return true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (TryFindWorkflowNode(item, flowId, out nodeData)) return true;
            }
        }
        nodeData = default;
        return false;
    }

    private static void CollectWorkflowApprovalCandidates(
        JsonElement element,
        string flowId,
        ICollection<WorkflowApprovalCandidate> result)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryGetString(element, "FLOWID", out var itemFlowId) &&
                itemFlowId == flowId &&
                TryGetString(element, "STATUS", out var status) && IsCompletedStatus(status) &&
                TryGetString(element, "AUTHKEY", out var authKey))
            {
                var abstracts = TryGetString(element, "ABSTRACTS", out var text) ? text : string.Empty;
                var kindHint = ReadLeaveKind(abstracts, out var typeNameHint);
                result.Add(new WorkflowApprovalCandidate(
                    authKey,
                    TryReadDateHint(abstracts),
                    TryReadLeaveHoursHint(abstracts),
                    kindHint,
                    typeNameHint));
                return;
            }

            foreach (var property in element.EnumerateObject())
            {
                CollectWorkflowApprovalCandidates(property.Value, flowId, result);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                CollectWorkflowApprovalCandidates(item, flowId, result);
            }
        }
    }

    private static void CollectDelayedApprovalCandidates(
        JsonElement element,
        ICollection<DelayedApprovalCandidate> result)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryGetString(element, "FLOWID", out var flowId) &&
                flowId == DelayedDeductionFlowId &&
                TryGetString(element, "STATUS", out var status) && IsCompletedStatus(status) &&
                TryGetString(element, "AUTHKEY", out var authKey))
            {
                var abstracts = TryGetString(element, "ABSTRACTS", out var text) ? text : string.Empty;
                result.Add(new DelayedApprovalCandidate(authKey, ReadDelayDateRange(abstracts)));
                return;
            }

            foreach (var property in element.EnumerateObject())
            {
                CollectDelayedApprovalCandidates(property.Value, result);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                CollectDelayedApprovalCandidates(item, result);
            }
        }
    }

    private static DelayedDeduction[] SelectDelayDetails(IEnumerable<DelayedDeduction> rows)
    {
        // 只比较同一张申请、同一天的行。汇总与明细既可能嵌套，也可能平级
        // （包括根数组）。不能拿无审批分钟数的外层跨度覆盖有明确分钟数的明细。
        var distinct = rows.GroupBy(item => (item.Date, item.Entry.RecordId))
            .Select(group => group.FirstOrDefault(item => item.ReportedMinutes && item.Entry.HasRange) ??
                group.FirstOrDefault(item => item.ReportedMinutes) ?? group.First()).ToArray();
        var verified = distinct.Where(item => item.ReportedMinutes && item.Entry.HasRange)
            .ToLookup(item => item.Date, item => item.Entry);
        return distinct.Where(item => item.ReportedMinutes || !verified[item.Date].Any(detail =>
            item.Entry.Start <= detail.Start && item.Entry.End >= detail.End)).ToArray();
    }

    private static void CollectDelayedDeductions(
        JsonElement element,
        string approvalKey,
        ICollection<DelayedDeduction> result,
        DateOnly? inheritedDate = null)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            // QHR 延时扣减表单中，BEGINTIME/ENDTIME 是首末卡，CARD 这组才是申请扣减区间。
            // 仅旧格式完全没有专用字段时才读取通用起止；缺一端时不能混用首末卡。
            var hasCardRange = HasProperty(element, "CARDBEGINTIME") || HasProperty(element, "CARDENDTIME");
            TryGetString(element, hasCardRange ? "CARDBEGINTIME" : "BEGINTIME", out var beginText);
            TryGetString(element, hasCardRange ? "CARDENDTIME" : "ENDTIME", out var endText);
            var rowDate = (TryGetString(element, "SHIFTTERM", out var shiftText) && TryParseDate(shiftText, out var parsedDate)) ||
                (!TimeOnly.TryParse(beginText, CultureInfo.InvariantCulture, out _) && TryParseDate(beginText, out parsedDate))
                ? parsedDate : inheritedDate;
            var children = new List<DelayedDeduction>();
            List<DelayedDeduction>? summaries = null;
            foreach (var property in element.EnumerateObject())
            {
                var target = property.Name.Equals("summary", StringComparison.OrdinalIgnoreCase)
                    ? summaries ??= [] : children;
                CollectDelayedDeductions(property.Value, approvalKey, target, rowDate);
            }
            if (summaries is not null)
            {
                // 明确标为 summary 的部分可能也附带整班分钟数。只在对应日期
                // 缺少明细时回退使用它，不误删其他有独立审批时长的重叠行。
                var detailDates = children.Select(row => row.Date).ToHashSet();
                children.AddRange(summaries.Where(row => !detailDates.Contains(row.Date)));
            }
            var hasAmount = TryGetDouble(element, "AMOUNT", out var minutes) && double.IsFinite(minutes);
            if (children.Count > 0)
            {
                // Detail rows win over the enclosing attendance window. Distinguish
                // a summary amount from an additional deduction; don't count both.
                var distinct = SelectDelayDetails(children);
                // A quantified detail is independent of the outer (possibly full-shift)
                // amount. Only use the parent to check children that lack their own amount.
                var inferred = distinct.Where(item => !item.ReportedMinutes).ToArray();
                if (hasAmount && minutes >= 0 && inferred.Length > 0 &&
                    Math.Abs(distinct.Sum(item => item.Entry.Minutes) - minutes) > 0.005)
                {
                    foreach (var child in distinct.Where(item => item.ReportedMinutes)) result.Add(child);
                    var remaining = minutes - distinct.Where(item => item.ReportedMinutes).Sum(item => item.Entry.Minutes);
                    if (remaining > 0)
                    {
                        var amountDate = rowDate ?? inferred[0].Date;
                        var key = TryGetString(element, "ID", out var id) ? id : "summary";
                        result.Add(new DelayedDeduction(amountDate, new DelayedDeductionEntry(
                            $"{approvalKey}:{amountDate:yyyyMMdd}:{key}:pending", null, null, remaining)
                            { DetailReviewed = true }, true));
                    }
                    return;
                }
                foreach (var child in distinct) result.Add(child);
                return;
            }
            if (rowDate is DateOnly date)
            {
                if (!hasAmount && TryGetString(element, "AMOUNT", out _) &&
                    (beginText.Length > 0 || endText.Length > 0))
                    throw new InvalidDataException("延时工时审批时长格式无法核实");
                var start = ReadApprovalTime(beginText, date);
                var end = ReadApprovalTime(endText, start is DateTime first ? DateOnly.FromDateTime(first) : date);
                var startIsTime = TimeOnly.TryParse(beginText, CultureInfo.InvariantCulture, out var beginClock);
                var endIsTime = TimeOnly.TryParse(endText, CultureInfo.InvariantCulture, out _);
                if (startIsTime && !endIsTime && end is DateTime datedEnd)
                {
                    start = DateOnly.FromDateTime(datedEnd).ToDateTime(beginClock);
                    if (start > datedEnd) start = start.Value.AddDays(-1);
                }
                if (start.HasValue && end < start && endIsTime)
                    end = end.Value.AddDays(1); // 只有纯时刻才需要推断跨午夜。
                if (hasAmount ? minutes > 0 : start.HasValue && end > start)
                {
                    if (!hasAmount) minutes = (end!.Value - start!.Value).TotalMinutes;
                    var key = TryGetString(element, "ID", out var id) ? id :
                        FormattableString.Invariant($"{approvalKey}:{date:yyyy-MM-dd}:{beginText}:{endText}:{minutes}");
                    result.Add(new DelayedDeduction(date, new DelayedDeductionEntry(key, start, end, minutes)
                        { TimeOnlyRange = startIsTime && endIsTime, DetailReviewed = true, PeerReviewed = true }, hasAmount));
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var rows = new List<DelayedDeduction>();
            foreach (var item in element.EnumerateArray())
                CollectDelayedDeductions(item, approvalKey, rows, inheritedDate);
            foreach (var row in SelectDelayDetails(rows)) result.Add(row);
        }
    }

    private static DateTime? ReadApprovalTime(string text, DateOnly shiftDate)
    {
        if (!text.Contains(':')) return null; // 只给了日期不是从零点开始。
        if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, out var time)) return shiftDate.ToDateTime(time);
        return TryParseDateTime(text, out var parsed) ? parsed : null;
    }

    private static void CollectApprovedLeaves(
        JsonElement element,
        ICollection<ApprovedLeave> result,
        LeaveKind inheritedKind = LeaveKind.Unknown,
        string inheritedTypeName = "")
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var localKind = ReadLeaveKindFromObject(element, out var localTypeName);
            if (localKind == LeaveKind.Unknown)
            {
                localKind = inheritedKind;
                localTypeName = inheritedTypeName;
            }
            // 有逐日明细时优先使用，不能再分摊外层汇总。
            var before = result.Count;
            foreach (var property in element.EnumerateObject())
                CollectApprovedLeaves(property.Value, result, localKind, localTypeName);
            if (result.Count != before) return;
            if (TryGetDouble(element, "AMOUNT", out var hours) && hours > 0 &&
                TryGetString(element, "BEGINTIME", out var beginText) &&
                TryParseDateTime(beginText, out var beginTime))
            {
                var recordId = TryGetString(element, "ID", out var id) ? id : string.Empty;
                DateTime? endTime = null;
                if (TryGetString(element, "ENDTIME", out var endText) &&
                    TryParseDateTime(endText, out var parsedEnd))
                {
                    endTime = parsedEnd;
                }
                AddApprovedLeaveDays(result, beginTime, endTime, hours, localKind, localTypeName, recordId);
                return;
            }

        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                CollectApprovedLeaves(item, result, inheritedKind, inheritedTypeName);
            }
        }
    }

    private static DelayDateRange? ReadDelayDateRange(string text)
    {
        // 跨日摘要中的首日可能不在本次查询范围内。详情失败时保护整个区间，
        // 无可靠日期则不能把任何已缓存的申请视为撤销。
        var dates = new List<DateOnly>();
        foreach (Match match in Regex.Matches(text, @"(?<!\d)\d{4}-\d{1,2}-\d{1,2}(?!\d)"))
        {
            if (!TryParseDate(match.Value, out var date)) return null;
            dates.Add(date);
        }
        return dates.Count == 0 ? null : new DelayDateRange(dates.Min(), dates.Max());
    }

    private static DateOnly? TryReadDateHint(string text)
    {
        var match = Regex.Match(text, @"\b\d{4}-\d{2}-\d{2}\b");
        return match.Success && TryParseDate(match.Value, out var date) ? date : null;
    }

    private static double TryReadLeaveHoursHint(string text)
    {
        var match = Regex.Match(
            text,
            @"\|\s*(?<hours>\d+(?:\.\d+)?)\s*(?:小时|hours?)\s*\|",
            RegexOptions.IgnoreCase);
        return match.Success &&
               double.TryParse(match.Groups["hours"].Value, NumberStyles.Float,
                   CultureInfo.InvariantCulture, out var hours)
            ? Math.Max(0, hours)
            : 0;
    }

    private static LeaveKind ReadLeaveKindFromObject(JsonElement element, out string typeName)
    {
        var preferredNames = new[]
        {
            "LEAVETYPE", "LEAVE_TYPE", "VACATIONTYPE", "VACATION_TYPE", "ABSTYPE", "ABSENCE_TYPE",
            "HOLIDAYTYPE", "HOLIDAY_TYPE", "HOLTYPE", "LEAVEKIND", "LEAVE_KIND", "VACATIONKIND",
            "TYPE", "TYPENAME", "TYPE_NAME", "KIND", "KINDNAME"
        };
        foreach (var name in preferredNames)
        {
            if (!TryGetString(element, name, out var value)) continue;
            var kind = ReadLeaveKind(value, out typeName);
            if (kind != LeaveKind.Unknown) return kind;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String) continue;
            var kind = ReadLeaveKind(property.Value.GetString() ?? string.Empty, out typeName);
            if (kind != LeaveKind.Unknown) return kind;
        }
        typeName = string.Empty;
        return LeaveKind.Unknown;
    }

    private static LeaveKind ReadLeaveKind(string text, out string typeName)
    {
        if (text.Contains("年假", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("annual leave", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("annual vacation", StringComparison.OrdinalIgnoreCase))
        {
            typeName = "年假";
            return LeaveKind.Annual;
        }
        if (text.Contains("事假", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("personal leave", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("unpaid leave", StringComparison.OrdinalIgnoreCase))
        {
            typeName = "事假";
            return LeaveKind.Personal;
        }
        typeName = string.Empty;
        return LeaveKind.Unknown;
    }

    private static void AddApprovedLeaveDays(
        ICollection<ApprovedLeave> result,
        DateTime beginTime,
        DateTime? endTime,
        double totalHours,
        LeaveKind kind,
        string typeName,
        string recordId)
    {
        var startDate = DateOnly.FromDateTime(beginTime);
        var finalDate = endTime is null || endTime.Value < beginTime
            ? startDate
            : DateOnly.FromDateTime(endTime.Value);
        var dates = new List<DateOnly>();
        for (var date = startDate; date <= finalDate; date = date.AddDays(1))
        {
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) dates.Add(date);
        }
        if (dates.Count == 0) dates.Add(startDate);

        // 没有逐日明细的跨日汇总，按起止时间与常规工作时段的交集分配审批总数。
        var weights = dates.Select(day =>
        {
            double HoursIn(int from, int to)
            {
                var start = day.ToDateTime(new TimeOnly(from, 0));
                var end = day.ToDateTime(new TimeOnly(to, 0));
                if (beginTime > start) start = beginTime;
                if (endTime is DateTime stop && stop < end) end = stop;
                return Math.Max(0, (end - start).TotalHours);
            }
            return HoursIn(9, 12) + HoursIn(13, 18);
        }).ToArray();
        if (weights.All(hours => hours == 0)) Array.Fill(weights, 1d);
        var weight = weights.Sum();
        var last = Array.FindLastIndex(weights, value => value > 0);
        var remaining = Math.Max(0, totalHours);
        for (var index = 0; index < dates.Count && remaining > 0; index++)
        {
            var date = dates[index];
            var capacity = index == last ? remaining : Math.Min(remaining, totalHours * weights[index] / weight);
            var allocated = Math.Round(Math.Max(0, capacity), 4, MidpointRounding.AwayFromZero);
            if (allocated <= 0) continue;
            result.Add(new ApprovedLeave(
                date,
                allocated,
                kind,
                typeName,
                string.IsNullOrWhiteSpace(recordId) ? string.Empty : $"{recordId}:{date:yyyyMMdd}"));
            remaining = Math.Max(0, remaining - allocated);
        }
    }

    private static bool IsCompletedStatus(string status) =>
        status.Equals("完成", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("Finish", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("Finished", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("Completed", StringComparison.OrdinalIgnoreCase);

    private async Task<IReadOnlyList<CardLog>> FetchCardMonthAsync(
        DateOnly month,
        CancellationToken cancellationToken)
    {
        var payload = CreateMonthPayload(month, "SE0302");
        var path = $"ajax/function/alist!{AttendanceAuthKey}.{CardFormId}";
        var body = await PostJsonAsync(path, payload, true, cancellationToken);
        using var document = JsonDocument.Parse(body);
        var result = new List<CardLog>();
        CollectCardLogs(document.RootElement, result);
        return result;
    }

    private async Task<IReadOnlyList<AttendanceSummary>> FetchAttendanceSummaryMonthAsync(
        DateOnly month,
        CancellationToken cancellationToken)
    {
        var payload = CreateMonthPayload(month, "SE0398");
        var path = $"ajax/function/alist!{AttendanceAuthKey}.{AttendanceSummaryFormId}";
        var body = await PostJsonAsync(path, payload, true, cancellationToken);
        using var document = JsonDocument.Parse(body);
        var result = new List<AttendanceSummary>();
        CollectAttendanceSummaries(document.RootElement, result);
        return result;
    }

    private static string CreateMonthPayload(DateOnly month, string functionKey) =>
        JsonSerializer.Serialize(new
        {
            appParam = new { TERM = $"{month:yyyy-MM-dd}T00:00:00.000Z" },
            appFnKey = functionKey,
            formData = new { }
        });

    private async Task<string> PostJsonAsync(
        string relativePath,
        string json,
        bool retryOnExpiredSession,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Post, new Uri(_baseUri, relativePath), _cookieHeader);
        request.Headers.Referrer = _baseUri;
        request.Headers.Accept.ParseAdd("application/json, text/plain, */*");
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (retryOnExpiredSession && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _cookieHeader = string.Empty;
            await LoginAsync(cancellationToken);
            return await PostJsonAsync(relativePath, json, false, cancellationToken);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"QHR 请求失败 HTTP {(int)response.StatusCode}：{Shorten(body)}");
        }
        return body;
    }

    private async Task<string> FollowForCookieAsync(
        HttpResponseMessage response,
        string cookieHeader,
        CancellationToken cancellationToken)
    {
        var current = response;
        for (var i = 0; i < 4 && current.Headers.Location is not null; i++)
        {
            var target = current.Headers.Location.IsAbsoluteUri
                ? current.Headers.Location
                : new Uri(_baseUri, current.Headers.Location);
            using var request = CreateRequest(HttpMethod.Get, target, cookieHeader);
            var next = await _httpClient.SendAsync(request, cancellationToken);
            var cookie = ReadCookie(next, "MCHRID");
            if (!string.IsNullOrWhiteSpace(cookie))
            {
                next.Dispose();
                return cookie;
            }
            if (!ReferenceEquals(current, response)) current.Dispose();
            current = next;
        }
        if (!ReferenceEquals(current, response)) current.Dispose();
        return string.Empty;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, Uri uri, string cookieHeader)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) QHR-Overtime/1.0");
        return request;
    }

    private static string ReadCookie(HttpResponseMessage response, string name)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)) return string.Empty;
        var prefix = name + "=";
        foreach (var value in values)
        {
            foreach (var part in value.Split(','))
            {
                var text = part.Trim();
                var index = text.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
                if (index < 0) continue;
                var start = index + prefix.Length;
                var end = text.IndexOf(';', start);
                return (end < 0 ? text[start..] : text[start..end]).Trim();
            }
        }
        return string.Empty;
    }

    private static void CollectCardLogs(JsonElement element, ICollection<CardLog> result)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryGetString(element, "CARDTIME", out var cardTimeText) &&
                DateTime.TryParseExact(cardTimeText, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var cardTime))
            {
                var shiftText = TryGetString(element, "SHIFTTERM", out var value)
                    ? value
                    : cardTime.ToString("yyyy-MM-dd");
                if (DateOnly.TryParseExact(shiftText, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var shiftDate))
                {
                    result.Add(new CardLog(shiftDate, cardTime));
                }
                return;
            }
            foreach (var property in element.EnumerateObject()) CollectCardLogs(property.Value, result);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) CollectCardLogs(item, result);
        }
    }

    private static void CollectAttendanceSummaries(
        JsonElement element,
        ICollection<AttendanceSummary> result)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryGetString(element, "TERM", out var termText) &&
                TryParseDate(termText, out var date) &&
                (HasProperty(element, "ABST") || HasProperty(element, "ABST_1") ||
                 HasProperty(element, "C018") || HasProperty(element, "C018_1")))
            {
                var leaveHours = ReadPreferredNumber(element, "ABST_1", "ABST");
                var mealCount = ReadPreferredNumber(element, "C018_1", "C018");
                var shiftName = TryGetString(element, "SHIFT", out var shift) ? shift : string.Empty;
                result.Add(new AttendanceSummary(date, leaveHours, mealCount, shiftName));
                return;
            }

            foreach (var property in element.EnumerateObject())
            {
                CollectAttendanceSummaries(property.Value, result);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                CollectAttendanceSummaries(item, result);
            }
        }
    }

    private static double ReadPreferredNumber(JsonElement element, string preferredName, string fallbackName)
    {
        if (TryGetDouble(element, preferredName, out var preferred) && preferred > 0) return preferred;
        return TryGetDouble(element, fallbackName, out var fallback) ? fallback : Math.Max(0, preferred);
    }

    private static bool TryGetDouble(JsonElement element, string name, out double value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetDouble(out value))
            {
                return true;
            }

            var text = property.Value.ToString().Trim();
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
                   double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value);
        }
        value = 0;
        return false;
    }

    private static bool HasProperty(JsonElement element, string name) =>
        element.EnumerateObject().Any(property =>
            property.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        value = default;
        return false;
    }

    private static bool TryParseDateTime(string value, out DateTime dateTime)
    {
        return DateTime.TryParse(value, CultureInfo.InvariantCulture,
                   DateTimeStyles.AllowWhiteSpaces, out dateTime) ||
               DateTime.TryParse(value, CultureInfo.CurrentCulture,
                   DateTimeStyles.AllowWhiteSpaces, out dateTime);
    }

    private static bool TryParseDate(string value, out DateOnly date)
    {
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out date)) return true;
        if (DateTime.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var dateTime))
        {
            date = DateOnly.FromDateTime(dateTime);
            return true;
        }
        date = default;
        return false;
    }

    private static bool TryGetString(JsonElement element, string name, out string value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value.ToString().Trim();
            return value.Length > 0;
        }
        value = string.Empty;
        return false;
    }

    private static bool IsRedirect(HttpStatusCode statusCode) => (int)statusCode is >= 300 and < 400;
    private static string NormalizeToken(string token) =>
        token.Trim().StartsWith("bearer", StringComparison.OrdinalIgnoreCase)
            ? token.Trim()[6..].Trim()
            : token.Trim();
    private static string Shorten(string text) => text.Length <= 180 ? text : text[..180];

    public void Dispose() => _httpClient.Dispose();

    private sealed record CardLog(DateOnly ShiftDate, DateTime CardTime);
    private sealed record AttendanceSummary(
        DateOnly Date,
        double LeaveHours,
        double MealAllowanceCount,
        string ShiftName);
    private sealed record DelayedApprovalCandidate(string AuthKey, DelayDateRange? DateHint);
    private sealed record DelayedDeduction(DateOnly Date, DelayedDeductionEntry Entry, bool ReportedMinutes);
    private sealed record WorkflowApprovalCandidate(
        string AuthKey,
        DateOnly? DateHint,
        double HoursHint,
        LeaveKind KindHint,
        string TypeNameHint);
    private sealed record ApprovedLeave(
        DateOnly Date,
        double Hours,
        LeaveKind Kind,
        string TypeName,
        string RecordId);
    private sealed record ApprovedLeaveCandidateResult(
        IReadOnlyList<ApprovedLeave> Leaves,
        bool HadUnresolvedType);
    private sealed record ApprovedLeaveFetchResult(
        IReadOnlyDictionary<DateOnly, IReadOnlyList<LeaveEntry>> LeavesByDate,
        bool BackfillComplete);
}
