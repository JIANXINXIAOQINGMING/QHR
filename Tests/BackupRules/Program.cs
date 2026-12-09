using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using QHR.Models;
using QHR.Services;

// Windows only (DPAPI). Both simulated installations use new, isolated storage.
const string account = "holiday-backup-test";
const string testPassword = "synthetic-fixture-only";
var root = Directory.CreateTempSubdirectory("qhr-backup-rules-");
try
{
    var date = new DateOnly(2026, 10, 1);
    var holiday = new AttendanceRecord { Date = date, ClockIn = date.ToDateTime(new(9, 0)), HolidayUsesWeekendRate = true };
    var otherDay = holiday with { Date = date.AddDays(1), ClockIn = null, HolidayUsesWeekendRate = false };
    var source = new SettingsService(Path.Combine(root.FullName, "source"));
    var destination = new SettingsService(Path.Combine(root.FullName, "destination"));
    var sourceCache = new EncryptedAttendanceCache(source, account);
    var targetCache = new EncryptedAttendanceCache(destination, account);
    var exporter = new DataBackupService(source, new(), account);
    var importer = new DataBackupService(destination, new(), account);
    var path = Path.Combine(root.FullName, "current.qhrbackup");
    await sourceCache.SaveAsync([holiday, otherDay]);
    await exporter.ExportAsync(path, testPassword);
    using (var package = await importer.OpenAsync(path, testPassword))
    {
        Check("Export marks rate selections as present", package.Manifest.IncludesHolidayRateSelections);
        await importer.ImportAsync(package, BackupConflictMode.UseBackup);
        var restored = await targetCache.LoadAsync();
        Check("Reopen and restore preserves each date's own rate",
            restored.Count == 2 && restored[0].HolidayUsesWeekendRate && !restored[1].HolidayUsesWeekendRate);

        await targetCache.SaveAsync([holiday with { HolidayUsesWeekendRate = false }, otherDay with { HolidayUsesWeekendRate = true }]);
        Check("Modern backups detect both changed selections", (await importer.InspectConflictsAsync(package)).AttendanceConflicts == 2);
        await importer.ImportAsync(package, BackupConflictMode.KeepLocal);
        restored = await targetCache.LoadAsync();
        Check("Keep Local retains both selections", !restored[0].HolidayUsesWeekendRate && restored[1].HolidayUsesWeekendRate);
        await importer.ImportAsync(package, BackupConflictMode.UseBackup);
        restored = await targetCache.LoadAsync();
        Check("Use Backup restores both explicit weekend and default holiday rates",
            restored[0].HolidayUsesWeekendRate && !restored[1].HolidayUsesWeekendRate);
    }

    var legacyPath = Path.Combine(root.FullName, "legacy.qhrbackup");
    WriteLegacyFixture(legacyPath);
    using (var legacy = await importer.OpenAsync(legacyPath, testPassword))
    {
        Check("Old manifest lacking the capability is recognized", !legacy.Manifest.IncludesHolidayRateSelections);
        Check("Absent choice in old backup alone isn't a conflict", (await importer.InspectConflictsAsync(legacy)).AttendanceConflicts == 0);
        await targetCache.SaveAsync([holiday with { ClockIn = date.ToDateTime(new(8, 0)) }, otherDay]);
        Check("Other attendance conflicts still count for legacy backups", (await importer.InspectConflictsAsync(legacy)).AttendanceConflicts == 1);
        await importer.ImportAsync(legacy, BackupConflictMode.UseBackup);
        var restored = (await targetCache.LoadAsync()).Single(d => d.Date == date);
        Check("Use Backup restores old punches without resetting local holiday rate",
            restored.ClockIn == holiday.ClockIn && restored.HolidayUsesWeekendRate);
    }
}
finally
{
    if (root.Name.StartsWith("qhr-backup-rules-", StringComparison.Ordinal) &&
        string.Equals(root.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase))
        root.Delete(recursive: true);
}

static void Check(string test, bool result)
{
    if (!result) throw new InvalidOperationException(test);
    Console.WriteLine($"PASS {test}");
}

// Produce a minimal pre-selection v1 archive without using modern DTOs or the exporter.
// This exercises deserialization of genuinely missing fields, not just a false flag.
static void WriteLegacyFixture(string path)
{
    using var zip = new MemoryStream();
    using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, true))
    {
        foreach (var (name, json) in new[] {
            ("manifest", """{"FormatVersion":1,"Account":"holiday-backup-test","AttendanceCount":1}"""),
            ("attendance", """[{"Date":"2026-10-01","ClockIn":"2026-10-01T09:00:00"}]"""),
            ("settings", "{}"), ("goal", "{}") })
        {
            using var entry = archive.CreateEntry(name + ".json").Open();
            entry.Write(Encoding.UTF8.GetBytes(json));
        }
    }
    const int iterations = 240_000;
    var salt = RandomNumberGenerator.GetBytes(16);
    var key = Rfc2898DeriveBytes.Pbkdf2(testPassword, salt, iterations, HashAlgorithmName.SHA256, 64);
    using var aes = Aes.Create();
    aes.Key = key[..32];
    using var payload = new MemoryStream();
    using var writer = new BinaryWriter(payload, Encoding.UTF8, true);
    writer.Write("QHRBAK01"u8);
    writer.Write(1);
    writer.Write(iterations);
    writer.Write(salt);
    writer.Write(aes.IV);
    writer.Write(aes.EncryptCbc(zip.ToArray(), aes.IV));
    writer.Write(HMACSHA256.HashData(key[32..], payload.ToArray()));
    File.WriteAllBytes(path, payload.ToArray());
}
