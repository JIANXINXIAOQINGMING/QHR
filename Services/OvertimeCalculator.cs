using System.Globalization;
using QHR.Models;

namespace QHR.Services;

public sealed class OvertimeCalculator
{
    private const double Epsilon = 0.0001;

    public IReadOnlyList<OvertimeRecord> Calculate(
        IEnumerable<AttendanceRecord> attendance,
        IReadOnlyDictionary<DateOnly, HolidayInfo> calendar,
        AppSettings settings)
    {
        var records = attendance
            .OrderBy(item => item.Date)
            .Select(day => BuildDailyRecord(day, calendar, settings))
            .ToList();

        foreach (var record in records)
        {
            record.GrossOvertimePay = decimal.Round(
                (decimal)Math.Max(0, record.ActualHours) * record.HourlyRate,
                2,
                MidpointRounding.AwayFromZero);
        }
        ReconcileMonthlyGrossOvertimePay(records);

        ApplyMonthlyPersonalLeaveDeduction(records, settings);
        foreach (var record in records)
        {
            record.UncappedOvertimePay = decimal.Round(
                (decimal)record.SettlementHours * record.HourlyRate,
                2,
                MidpointRounding.AwayFromZero);
        }
        ReconcileMonthlyUncappedOvertimePay(records);
        foreach (var record in records)
        {
            record.OvertimePay = record.UncappedOvertimePay;
        }
        ApplyMonthlyOvertimePayCap(records, settings);
        foreach (var record in records)
        {
            record.Amount = record.OvertimePay + record.MealAllowance;
        }
        return records;
    }

    private static void ReconcileMonthlyGrossOvertimePay(IReadOnlyList<OvertimeRecord> records)
    {
        // 总加班费排除延时工时，但尚未抵扣事假和封顶。按月、日期类型和费率统一处理舍入差，
        // 让日历逐日金额相加后与“总加班费”严格一致。
        foreach (var group in records
                     .GroupBy(item => new
                     {
                         item.Date.Year,
                         item.Date.Month,
                         item.Kind,
                         item.HourlyRate
                     }))
        {
            var target = decimal.Round(
                (decimal)Math.Max(0, group.Sum(item => item.ActualHours)) * group.Key.HourlyRate,
                2,
                MidpointRounding.AwayFromZero);
            var current = group.Sum(item => item.GrossOvertimePay);
            var difference = target - current;
            if (difference == 0) continue;

            var adjustmentRecord = group
                .Where(item => item.ActualHours > Epsilon)
                .OrderBy(item => item.Date)
                .LastOrDefault();
            if (adjustmentRecord is not null)
            {
                adjustmentRecord.GrossOvertimePay += difference;
            }
        }
    }

    private static void ReconcileMonthlyUncappedOvertimePay(IReadOnlyList<OvertimeRecord> records)
    {
        // 工资侧按“月份 + 日期类型 + 费率”的总小时计算金额，再统一保留到分。
        // 日历仍展示逐日金额，最后一个有效日期承接最多几分钱的舍入差，确保月合计一致。
        foreach (var group in records
                     .GroupBy(item => new
                     {
                         item.Date.Year,
                         item.Date.Month,
                         item.Kind,
                         item.HourlyRate
                     }))
        {
            var target = decimal.Round(
                (decimal)group.Sum(item => item.SettlementHours) * group.Key.HourlyRate,
                2,
                MidpointRounding.AwayFromZero);
            var current = group.Sum(item => item.UncappedOvertimePay);
            var difference = target - current;
            if (difference == 0) continue;

            var adjustmentRecord = group
                .Where(item => item.SettlementHours > Epsilon)
                .OrderBy(item => item.Date)
                .LastOrDefault();
            if (adjustmentRecord is not null)
            {
                adjustmentRecord.UncappedOvertimePay += difference;
            }
        }
    }

    private static void ApplyMonthlyOvertimePayCap(
        IReadOnlyList<OvertimeRecord> records,
        AppSettings settings)
    {
        if (!settings.EnableOvertimePayCap || settings.MonthlyOvertimePayCap <= 0) return;

        var monthlyCap = decimal.Round(
            settings.MonthlyOvertimePayCap,
            2,
            MidpointRounding.AwayFromZero);
        foreach (var month in records.GroupBy(item => new { item.Date.Year, item.Date.Month }))
        {
            var remaining = monthlyCap;
            var cappedRecords = month
                .Where(item => settings.OvertimePayCapEffectiveDate is not DateOnly effectiveDate ||
                               item.Date >= effectiveDate)
                .Where(item => !settings.ExcludeHolidayPayFromCap || item.Kind != DayKind.Holiday)
                .OrderBy(item => item.Date);

            foreach (var record in cappedRecords)
            {
                var uncappedPay = Math.Max(0, record.UncappedOvertimePay);
                var actualPay = Math.Min(uncappedPay, remaining);
                record.OvertimePay = actualPay;
                record.CapDeductedPay = uncappedPay - actualPay;
                remaining = Math.Max(0, remaining - actualPay);

                if (record.CapDeductedPay <= 0 || record.HourlyRate <= 0) continue;

                record.CapExcludedHours = Math.Round(
                    Math.Min(
                        record.SettlementHours,
                        (double)(record.CapDeductedPay / record.HourlyRate)),
                    6,
                    MidpointRounding.AwayFromZero);
                record.SourceDescription +=
                    $"；月度加班费封顶少计 ¥{record.CapDeductedPay:0.##}，" +
                    $"无效加班 {FormatDuration(record.CapExcludedHours)}";
            }
        }
    }

    public static IReadOnlyList<SummaryRow> BuildMonthlySummary(IEnumerable<OvertimeRecord> records) =>
        records.GroupBy(item => new { item.Date.Year, item.Date.Month })
            .OrderByDescending(group => group.Key.Year)
            .ThenByDescending(group => group.Key.Month)
            .Select(group => BuildSummary(group, $"{group.Key.Year} 年 {group.Key.Month:00} 月"))
            .ToArray();

    public static bool HasUnverifiedSettlement(IEnumerable<OvertimeRecord> ledger, IEnumerable<OvertimeRecord> scopedRecords)
    {
        // 同月其他日期的抵扣也可能改变分配给本目标的事假或封顶金额。
        var months = scopedRecords.Select(item => (item.Date.Year, item.Date.Month)).ToHashSet();
        return ledger.Any(item => item.HasUnverifiedDelay && item.GrossHours > 0 &&
            months.Contains((item.Date.Year, item.Date.Month)));
    }

    public static IReadOnlyList<SummaryRow> BuildYearlySummary(IEnumerable<OvertimeRecord> records) =>
        records.GroupBy(item => item.Date.Year)
            .OrderByDescending(group => group.Key)
            .Select(group => BuildSummary(group, $"{group.Key} 年"))
            .ToArray();

    public static decimal CalculateGrossOvertimePay(IEnumerable<OvertimeRecord> records) =>
        records
            .GroupBy(item => new
            {
                item.Date.Year,
                item.Date.Month,
                item.Kind,
                item.HourlyRate
            })
            .Sum(group => decimal.Round(
                (decimal)Math.Max(0, group.Sum(item => item.ActualHours)) * group.Key.HourlyRate,
                2,
                MidpointRounding.AwayFromZero));

    private static OvertimeRecord BuildDailyRecord(
        AttendanceRecord attendance,
        IReadOnlyDictionary<DateOnly, HolidayInfo> calendar,
        AppSettings settings)
    {
        var (kind, holidayName) = GetDayKind(attendance.Date, calendar);
        var rate = kind switch
        {
            DayKind.Holiday => settings.HolidayRate,
            DayKind.Weekend => settings.WeekendRate,
            _ => settings.WorkdayRate
        };
        var (gross, overlap, description) = GetOvertimeInterval(attendance, kind, settings);
        var rounding = Math.Clamp(settings.RoundingMinutes, 1, 240);
        var actualMinutes = Math.Floor((gross - overlap).TotalMinutes / rounding) * rounding;
        var hoursAfterDelay = Math.Round(actualMinutes / 60d, 6, MidpointRounding.AwayFromZero);
        if (hoursAfterDelay + Epsilon < Math.Max(0, settings.MinimumOvertimeHours)) hoursAfterDelay = 0;
        var approvedHours = attendance.LeaveEntries.Sum(item => Math.Max(0, item.Hours));
        var personalLeaveHours = Math.Round(attendance.LeaveEntries
            .Where(item => item.Kind == LeaveKind.Personal)
            .Sum(item => Math.Max(0, item.Hours)), 6, MidpointRounding.AwayFromZero);
        var annualLeaveHours = Math.Round(attendance.LeaveEntries
            .Where(item => item.Kind == LeaveKind.Annual)
            .Sum(item => Math.Max(0, item.Hours)), 6, MidpointRounding.AwayFromZero);
        if (overlap > TimeSpan.Zero)
        {
            description += $"；扣除重叠的延时工时 {FormatDuration(overlap.TotalHours)}";
        }
        if (annualLeaveHours > 0)
        {
            description += "；年假不抵扣加班";
        }
        var mealThreshold = kind == DayKind.Workday
            ? Math.Max(0, settings.WorkdayMealAllowanceMinimumHours)
            : Math.Max(0, settings.NonWorkdayMealAllowanceMinimumHours);
        var qualifiesForMealAllowance = hoursAfterDelay > 0 &&
                                        hoursAfterDelay + Epsilon >= mealThreshold;
        var mealAllowance = qualifiesForMealAllowance ? settings.MealAllowanceAmount : 0m;
        if (mealAllowance > 0)
        {
            description += $"；餐补 ¥{mealAllowance:0.##}";
        }

        return new OvertimeRecord
        {
            Date = attendance.Date,
            ClockInText = attendance.ClockIn?.ToString("HH:mm") ?? "--:--",
            ClockOutText = attendance.ClockOut?.ToString("HH:mm") ?? "--:--",
            Kind = kind,
            HolidayName = holidayName,
            HourlyRate = rate,
            GrossHours = gross.TotalHours,
            UnverifiedDelayMinutes = attendance.UnverifiedDelayMinutes,
            DelaySyncIncomplete = attendance.DelaySyncIncomplete,
            DelayDeductedHours = overlap.TotalHours,
            ActualHours = hoursAfterDelay,
            LeaveHours = approvedHours,
            UnclassifiedAbsenceHours = Math.Max(0, attendance.LeaveHours - approvedHours),
            PersonalLeaveHours = personalLeaveHours,
            AnnualLeaveHours = annualLeaveHours,
            LeaveSummaryText = BuildLeaveSummary(attendance),
            MealAllowance = mealAllowance,
            MealAllowanceCount = qualifiesForMealAllowance ? 1 : 0,
            SourceDescription = description
        };
    }

    private static void ApplyMonthlyPersonalLeaveDeduction(
        IReadOnlyList<OvertimeRecord> records,
        AppSettings settings)
    {
        if (!settings.DeductLeaveFromOvertime) return;

        foreach (var month in records.GroupBy(item => new { item.Date.Year, item.Date.Month }))
        {
            var remainingLeave = Math.Round(
                month.Sum(item => item.PersonalLeaveHours),
                6,
                MidpointRounding.AwayFromZero);
            if (remainingLeave <= Epsilon) continue;

            // 月度事假先抵低费率加班，避免把普通工作日事假放大成高倍费率扣款。
            foreach (var record in month
                         .Where(item => item.ActualHours > Epsilon)
                         .OrderBy(item => GetDeductionPriority(item.Kind))
                         .ThenBy(item => item.HourlyRate)
                         .ThenBy(item => item.Date))
            {
                if (remainingLeave <= Epsilon) break;
                var deducted = Math.Round(
                    Math.Min(record.ActualHours, remainingLeave),
                    6,
                    MidpointRounding.AwayFromZero);
                record.LeaveDeductedHours = deducted;
                remainingLeave = Math.Round(
                    Math.Max(0, remainingLeave - deducted),
                    6,
                    MidpointRounding.AwayFromZero);
            }
        }
    }

    private static int GetDeductionPriority(DayKind kind) => kind switch
    {
        DayKind.Workday => 0,
        DayKind.Weekend => 1,
        _ => 2
    };

    private static SummaryRow BuildSummary(IEnumerable<OvertimeRecord> source, string period)
    {
        var records = source.ToArray();
        return new SummaryRow
        {
            Period = period,
            OvertimeDays = records.Count(item => item.ActualHours > Epsilon),
            WorkdayHours = records.Where(item => item.Kind == DayKind.Workday).Sum(item => item.ActualHours),
            WeekendHours = records.Where(item => item.Kind == DayKind.Weekend).Sum(item => item.ActualHours),
            HolidayHours = records.Where(item => item.Kind == DayKind.Holiday).Sum(item => item.ActualHours),
            DelayDeductedHours = records.Sum(item => item.DelayDeductedHours),
            LeaveHours = records.Sum(item => item.LeaveHours),
            UnclassifiedAbsenceHours = records.Sum(item => item.UnclassifiedAbsenceHours),
            PersonalLeaveHours = records.Sum(item => item.PersonalLeaveHours),
            AnnualLeaveHours = records.Sum(item => item.AnnualLeaveHours),
            LeaveDeductedHours = records.Sum(item => item.LeaveDeductedHours),
            CapExcludedHours = records.Sum(item => item.CapExcludedHours),
            GrossOvertimePay = records.Sum(item => item.GrossOvertimePay),
            UncappedOvertimePay = records.Sum(item => item.UncappedOvertimePay),
            CapDeductedPay = records.Sum(item => item.CapDeductedPay),
            OvertimePay = records.Sum(item => item.OvertimePay),
            MealAllowanceCount = records.Sum(item => item.MealAllowanceCount),
            MealAllowance = records.Sum(item => item.MealAllowance),
            TotalAmount = records.Sum(item => item.Amount)
        };
    }

    private static (TimeSpan Gross, TimeSpan Overlap, string Description) GetOvertimeInterval(
        AttendanceRecord attendance,
        DayKind kind,
        AppSettings settings)
    {
        if (attendance.ClockIn is null || attendance.ClockOut is null ||
            attendance.ClockOut <= attendance.ClockIn)
        {
            var incompleteDayLeaveSummary = BuildLeaveSummary(attendance);
            return (TimeSpan.Zero, TimeSpan.Zero, attendance.LeaveHours > 0
                ? $"{incompleteDayLeaveSummary}；打卡不完整"
                : "打卡不完整，未计加班");
        }

        DateTime intervalStart;
        var workdayRuleText = string.Empty;
        if (kind == DayKind.Workday)
        {
            var earliestStart = ParseTime(settings.FlexibleWorkStartEarliest, new TimeOnly(8, 30));
            var latestStart = ParseTime(settings.FlexibleWorkStartLatest, new TimeOnly(9, 30));
            if (latestStart < earliestStart) (earliestStart, latestStart) = (latestStart, earliestStart);
            intervalStart = attendance.Date.ToDateTime(
                ParseTime(settings.WorkdayOvertimeStart, new TimeOnly(19, 0)));
            workdayRuleText = $"弹性上班 {earliestStart:HH:mm}-{latestStart:HH:mm}，{intervalStart:HH:mm} 后计时";
            if (attendance.ClockIn.Value > intervalStart) intervalStart = attendance.ClockIn.Value;
        }
        else
        {
            intervalStart = attendance.ClockIn.Value;
        }

        var intervalEnd = attendance.ClockOut.Value;
        if (intervalEnd <= intervalStart)
        {
            return (TimeSpan.Zero, TimeSpan.Zero, kind == DayKind.Workday
                ? $"末卡未超过工作日起算时间 {intervalStart:HH:mm}"
                : "首末卡时间无有效跨度");
        }

        // 裁剪到实际加班窗口，再取并集：申请重叠、重复审批、跨零点都不重复扣。
        var coveredUntil = intervalStart;
        var overlap = TimeSpan.Zero;
        var intervals = attendance.DelayedDeductions.Where(item => item.HasRange).Select(entry =>
        {
            var start = entry.Start!.Value;
            var end = entry.End!.Value;
            if (entry.TimeOnlyRange && intervalEnd.Date > attendance.ClockIn.Value.Date &&
                end <= attendance.ClockIn.Value && start.AddDays(1) < intervalEnd)
                return (Start: start.AddDays(1), End: end.AddDays(1));
            return (Start: start, End: end);
        });
        foreach (var entry in intervals.OrderBy(item => item.Start))
        {
            var start = entry.Start > coveredUntil ? entry.Start : coveredUntil;
            var end = entry.End < intervalEnd ? entry.End : intervalEnd;
            if (end <= start) continue;
            overlap += end - start;
            coveredUntil = end;
        }
        var description = kind == DayKind.Workday
            ? workdayRuleText
            : "首卡至末卡直算，不扣休息";
        var leaveSummary = BuildLeaveSummary(attendance);
        if (!string.IsNullOrWhiteSpace(leaveSummary))
        {
            description += $"；{leaveSummary}";
        }
        return (intervalEnd - intervalStart, overlap, description);
    }

    private static string BuildLeaveSummary(AttendanceRecord attendance)
    {
        var parts = attendance.LeaveEntries
            .Where(item => item.Hours > Epsilon)
            .GroupBy(item => item.TypeText)
            .Select(group => $"{group.Key} {FormatDuration(group.Sum(item => item.Hours))}")
            .ToList();
        var typedHours = attendance.LeaveEntries.Sum(item => Math.Max(0, item.Hours));
        var unknownHours = Math.Max(0, attendance.LeaveHours - typedHours);
        if (unknownHours > Epsilon) parts.Add($"未分类缺勤 {FormatDuration(unknownHours)}");
        return parts.Count == 0 ? string.Empty : string.Join("；", parts);
    }

    private static string FormatDuration(double hours)
    {
        var totalMinutes = (int)Math.Round(hours * 60d, MidpointRounding.AwayFromZero);
        var sign = totalMinutes < 0 ? "-" : string.Empty;
        var absoluteMinutes = Math.Abs(totalMinutes);
        return $"{sign}{absoluteMinutes / 60}h{absoluteMinutes % 60:00}m";
    }

    private static (DayKind Kind, string HolidayName) GetDayKind(
        DateOnly date,
        IReadOnlyDictionary<DateOnly, HolidayInfo> calendar)
    {
        if (calendar.TryGetValue(date, out var holiday))
        {
            if (!holiday.IsOffDay) return (DayKind.Workday, $"{holiday.Name}调休");

            return ChineseStatutoryHoliday.IsStatutory(holiday)
                ? (DayKind.Holiday, holiday.Name)
                : (DayKind.Weekend, $"{holiday.Name}假期");
        }
        return date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
            ? (DayKind.Weekend, string.Empty)
            : (DayKind.Workday, string.Empty);
    }

    private static TimeOnly ParseTime(string value, TimeOnly fallback) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var result)
            ? result
            : fallback;
}
