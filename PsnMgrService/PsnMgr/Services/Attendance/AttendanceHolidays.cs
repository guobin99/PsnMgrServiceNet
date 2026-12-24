using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>法定假：循环假 KQ_Holiday（MM-DD，CS 口径）+ 年度表 BS_KqHolidayYear（按年、区分放假/调休上班）。</summary>
    public static class AttendanceHolidays
    {
        public const string SyncConfigKey = "Kq.Holiday.SyncToCs";

        private class CyclicRow
        {
            public string HolidayDate { get; set; }
            public string HolidayName { get; set; }
        }

        private static bool YearValid(int year)
        {
            return year >= 2000 && year <= 2100;
        }

        private static bool SyncEnabled(SqlSession db)
        {
            return Att.Config(db, SyncConfigKey, "0").Trim() == "1";
        }

        private static object CyclicDto(CyclicRow x, int yearRefCount)
        {
            return new { holidayDate = x.HolidayDate, holidayName = x.HolidayName, yearRefCount = yearRefCount, usedInYearTable = yearRefCount > 0 };
        }

        private static CyclicRow LoadCyclic(SqlSession db, string date)
        {
            var r = db.QuerySingleRow("SELECT Holiday_Date, Holiday_Name FROM dbo.KQ_Holiday WHERE Holiday_Date=@d", SqlSession.P("@d", date));
            return r == null ? null : new CyclicRow { HolidayDate = Att.Str(r["Holiday_Date"]), HolidayName = Att.Str(r["Holiday_Name"]) };
        }

        public static AttResult ListCyclic()
        {
            using (var db = SqlAccess.Open())
            {
                var rows = db.QueryRows(@"
SELECT h.Holiday_Date, h.Holiday_Name,
       (SELECT COUNT(1) FROM dbo.BS_KqHolidayYear y WHERE SUBSTRING(y.Holiday_Date,6,5)=h.Holiday_Date) AS YearRefCount
  FROM dbo.KQ_Holiday h ORDER BY h.Holiday_Date").Select(r => new { row = new CyclicRow { HolidayDate = Att.Str(r["Holiday_Date"]), HolidayName = Att.Str(r["Holiday_Name"]) }, refs = Att.Int(r["YearRefCount"]) }).ToList();
                return AttResult.Success(new
                {
                    items = rows.Select(x => CyclicDto(x.row, x.refs)).ToList(),
                    total = rows.Count,
                    syncToCs = SyncEnabled(db),
                    syncConfigKey = SyncConfigKey,
                });
            }
        }

        public static AttResult CreateCyclic(AttHolidayRequest req, string userNo)
        {
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            using (var db = SqlAccess.Open())
            {
                var date = Att.Trim(req.HolidayDate).Replace("/", "-");
                int month, day;
                if (!Att.IsMonthDay(date, out month, out day)) return AttResult.Fail(400, Att.CodeHoliday, "法定假日期非法，应为 MM-DD 且为有效日期（如 05-01、02-29）");
                var name = Att.Trim(req.HolidayName);
                if (name.Length == 0) return AttResult.Fail(400, "40001", "法定假名称不能为空");
                if (Att.DbLen(name) > 20) return AttResult.Fail(400, "40001", "法定假名称过长：CS 字段 Holiday_Name 为 varchar(20)，最多 10 个汉字");
                if (db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Holiday WHERE Holiday_Date=@d", SqlSession.P("@d", date)) > 0)
                    return AttResult.Fail(409, Att.CodeHoliday, "循环法定假 " + date + " 已存在，不能重复新增");
                db.Exec("INSERT INTO dbo.KQ_Holiday(Holiday_Date, Holiday_Name) VALUES (@d, @n)", SqlSession.P("@d", date), SqlSession.P("@n", name));
                Att.Audit(db, userNo, "holiday", "create", "KQ_Holiday", date, null, date + " " + name, "新增循环法定假");
                return AttResult.Success(CyclicDto(new CyclicRow { HolidayDate = date, HolidayName = name }, 0), null, "循环法定假已新增");
            }
        }

        public static AttResult UpdateCyclic(string date, AttHolidayRequest req, string userNo)
        {
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            using (var db = SqlAccess.Open())
            {
                var key = Att.Trim(date).Replace("/", "-");
                var current = LoadCyclic(db, key);
                if (current == null) return AttResult.Fail(404, "40401", "循环法定假不存在或已被删除");
                var name = Att.Trim(req.HolidayName);
                if (name.Length == 0) return AttResult.Fail(400, "40001", "法定假名称不能为空");
                if (Att.DbLen(name) > 20) return AttResult.Fail(400, "40001", "法定假名称过长：CS 字段 Holiday_Name 为 varchar(20)，最多 10 个汉字");
                var affected = db.Exec("UPDATE dbo.KQ_Holiday SET Holiday_Name=@n WHERE Holiday_Date=@d", SqlSession.P("@n", name), SqlSession.P("@d", key));
                if (affected != 1) return AttResult.Fail(409, Att.CodeHoliday, "法定假记录已发生变化，请刷新后重试");
                Att.Audit(db, userNo, "holiday", "update", "KQ_Holiday", key, current.HolidayName, name, "修改循环法定假名称");
                var refs = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqHolidayYear WHERE SUBSTRING(Holiday_Date,6,5)=@d", SqlSession.P("@d", key));
                return AttResult.Success(CyclicDto(new CyclicRow { HolidayDate = key, HolidayName = name }, refs), null, "循环法定假已保存");
            }
        }

        public static AttResult DeleteCyclic(string date, AttConfirmRequest req, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                var key = Att.Trim(date).Replace("/", "-");
                var current = LoadCyclic(db, key);
                if (current == null) return AttResult.Fail(404, "40401", "循环法定假不存在或已被删除");
                var refs = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqHolidayYear WHERE SUBSTRING(Holiday_Date,6,5)=@d", SqlSession.P("@d", key));
                if (refs > 0 && (req == null || !req.Confirm))
                    return AttResult.Fail(409, Att.CodeHoliday, "循环法定假 " + key + " 已被年度节假日引用 " + refs + " 条，删除后次年该日不再放假，请二次确认后重试", new { requiresConfirm = true, yearRefCount = refs });
                db.Begin();
                try
                {
                    var affected = db.Exec("DELETE FROM dbo.KQ_Holiday WHERE Holiday_Date=@d", SqlSession.P("@d", key));
                    if (affected == 0)
                    {
                        db.Rollback();
                        return AttResult.Success(new { holidayDate = key, message = "记录已不存在" }, null, "记录已不存在");
                    }
                    Att.Audit(db, userNo, "holiday", "delete", "KQ_Holiday", key, key + " " + current.HolidayName, null, "删除循环法定假" + (refs > 0 ? "（年度表引用 " + refs + " 条，已二次确认）" : string.Empty));
                    db.Commit();
                    return AttResult.Success(new { holidayDate = key, message = "循环法定假已删除" }, null, "循环法定假已删除");
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }
        }

        public static AttResult GetYear(int year)
        {
            using (var db = SqlAccess.Open())
            {
                if (!YearValid(year)) return AttResult.Fail(400, Att.CodeHoliday, "年份必须在 2000–2100 之间");
                var rows = db.QueryRows(@"SELECT ID_KEY, Holiday_Year, Holiday_Date, Holiday_Name, Day_Type, Source, Remark, User_No, Update_Date
FROM dbo.BS_KqHolidayYear WHERE Holiday_Year=@y ORDER BY Holiday_Date", SqlSession.P("@y", year)).Select(r => new
                {
                    idKey = Att.Int(r["ID_KEY"]),
                    year = Att.Int(r["Holiday_Year"]),
                    holidayYear = Att.Int(r["Holiday_Year"]),
                    holidayDate = Att.Str(r["Holiday_Date"]),
                    holidayName = Att.Str(r["Holiday_Name"]),
                    dayType = Att.Int(r["Day_Type"]),
                    dayTypeText = Att.Int(r["Day_Type"]) == 0 ? "放假" : "调休上班",
                    source = Att.Int(r["Source"]),
                    sourceText = Att.Int(r["Source"]) == 1 ? "内置生成" : Att.Int(r["Source"]) == 3 ? "导入" : "手工新增",
                    remark = r["Remark"] == null ? null : Att.Str(r["Remark"]),
                    updateDate = r["Update_Date"] == null ? null : Convert.ToDateTime(r["Update_Date"]).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                }).ToList();
                var cyclic = db.QueryRows("SELECT Holiday_Date, Holiday_Name FROM dbo.KQ_Holiday ORDER BY Holiday_Date")
                    .Select(r => new { holidayDate = Att.Str(r["Holiday_Date"]), holidayName = Att.Str(r["Holiday_Name"]) }).ToList();
                return AttResult.Success(new
                {
                    year = year,
                    items = rows,
                    total = rows.Count,
                    summary = new
                    {
                        holidayCount = rows.Count(x => x.dayType == 0),
                        workdayCount = rows.Count(x => x.dayType == 1),
                        sourceCounts = new { import = rows.Count(x => x.source == 3), manual = rows.Count(x => x.source == 2), builtIn = rows.Count(x => x.source == 1) },
                    },
                    cyclic = cyclic,
                    cyclicCount = cyclic.Count,
                    syncToCs = SyncEnabled(db),
                    syncConfigKey = SyncConfigKey,
                    lastYear = db.ScalarInt("SELECT TOP 1 Holiday_Year FROM dbo.BS_KqHolidayYear ORDER BY Update_Date DESC, ID_KEY DESC"),
                });
            }
        }

        private static int ParseDayType(string raw)
        {
            var s = (raw ?? string.Empty).Trim().ToLowerInvariant();
            if (s == "0" || s == "放假" || s == "假日" || s == "假" || s == "休息" || s == "holiday" || s == "休") return 0;
            if (s == "1" || s == "上班" || s == "调休" || s == "调休上班" || s == "work" || s == "workday" || s == "班") return 1;
            return -1;
        }

        public class HolidayImportParsed
        {
            public int RowNo { get; set; }
            public string HolidayDate { get; set; }
            public string HolidayName { get; set; }
            public int DayType { get; set; }
            public string Error { get; set; }
        }

        private static List<HolidayImportParsed> ParseImportRows(int year, List<AttHolidayImportRow> rows)
        {
            var parsed = new List<HolidayImportParsed>();
            var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rows.Count; i++)
            {
                var r = rows[i] ?? new AttHolidayImportRow();
                var rawDate = Att.Trim(r.HolidayDate);
                if (rawDate.Length == 0) rawDate = Att.Trim(r.Date);
                rawDate = rawDate.Replace("/", "-");
                var name = Att.Trim(r.HolidayName);
                if (name.Length == 0) name = Att.Trim(r.Name);
                var rawType = r.DayType;
                if (rawType == null) rawType = r.Type;
                var item = new HolidayImportParsed { RowNo = i + 2, HolidayDate = rawDate, HolidayName = name, DayType = ParseDayType(rawType) };
                DateTime d;
                if (rawDate.Length == 0) item.Error = "日期不能为空";
                else if (!Att.IsDate(rawDate, out d)) item.Error = "日期格式非法，应为 yyyy-MM-dd";
                else if (d.Year != year) item.Error = "日期不在 " + year + " 年内";
                else if (name.Length == 0) item.Error = "名称不能为空";
                else if (Att.DbLen(name) > 30) item.Error = "名称不能超过 30 字节";
                else if (item.DayType < 0) item.Error = "类型必须为“放假”或“上班”（或 0/1）";
                if (item.Error == null)
                {
                    int firstRow;
                    if (seen.TryGetValue(rawDate, out firstRow))
                        item.Error = "与第 " + firstRow + " 行日期重复（同年同一日只能一条）";
                    else seen[rawDate] = item.RowNo;
                }
                parsed.Add(item);
            }
            // 重复日期的首行也标错，整批拒绝
            var dupDates = new HashSet<string>(parsed.Where(p => p.Error != null && p.Error.IndexOf("重复", StringComparison.Ordinal) >= 0 && p.HolidayDate.Length > 0).Select(p => p.HolidayDate), StringComparer.OrdinalIgnoreCase);
            foreach (var p in parsed)
            {
                if (p.Error == null && dupDates.Contains(p.HolidayDate)) p.Error = "同一年度同一日期在文件中出现多次";
            }
            return parsed;
        }

        public static AttResult ImportYear(int year, AttHolidayImportRequest req, string userNo)
        {
            if (!YearValid(year)) return AttResult.Fail(400, Att.CodeHoliday, "年份必须在 2000–2100 之间");
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            var rows = req.Rows ?? new List<AttHolidayImportRow>();
            if (rows.Count == 0) return AttResult.Fail(400, Att.CodeHoliday, "没有可导入的数据行");
            if (rows.Count > 400) return AttResult.Fail(409, Att.CodeHoliday, "单批最多 400 行，当前 " + rows.Count + " 行，请分批导入");
            var parsed = ParseImportRows(year, rows);
            var errors = parsed.Where(p => p.Error != null).ToList();
            var resultRows = parsed.Select(p => new
            {
                row = p.RowNo,
                holidayDate = p.HolidayDate,
                holidayName = p.HolidayName,
                dayType = p.DayType,
                dayTypeText = p.DayType == 0 ? "放假" : p.DayType == 1 ? "调休上班" : "非法",
                valid = p.Error == null,
                error = p.Error,
            }).ToList();

            if (req.DryRun)
            {
                return AttResult.Success(new
                {
                    year = year,
                    dryRun = true,
                    total = parsed.Count,
                    validCount = parsed.Count - errors.Count,
                    invalidCount = errors.Count,
                    canImport = errors.Count == 0,
                    rows = resultRows,
                    message = errors.Count == 0 ? "预校验通过，共 " + parsed.Count + " 行" : "预校验发现 " + errors.Count + " 行错误，修正后重试（整批不会入库）",
                });
            }
            if (errors.Count > 0)
                return AttResult.Fail(409, Att.CodeHoliday, "导入预校验失败：" + errors[0].Error + "（第 " + errors[0].RowNo + " 行），整批未入库", new { year = year, errors = resultRows.Where(x => !x.valid).ToList(), rows = resultRows });

            using (var db = SqlAccess.Open())
            {
                if (!Att.TryAppLock(db, "KQ.Holiday." + year, 5000))
                    return AttResult.Fail(409, Att.CodeHoliday, "该年度节假日正在被其他操作保存，请稍后重试");
                try
                {
                    var beforeCount = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqHolidayYear WHERE Holiday_Year=@y", SqlSession.P("@y", year));
                    var isMerge = string.Equals((req.Mode ?? string.Empty).Trim(), "merge", StringComparison.OrdinalIgnoreCase) || req.Replace == false;
                    var source = req.Source.HasValue ? req.Source.Value : 3;
                    if (source != 1 && source != 2 && source != 3) source = 3;
                    db.Begin();
                    try
                    {
                        if (!isMerge)
                            db.Exec("DELETE FROM dbo.BS_KqHolidayYear WHERE Holiday_Year=@y", SqlSession.P("@y", year));
                        foreach (var p in parsed.OrderBy(p => p.HolidayDate))
                        {
                            var existing = db.Scalar("SELECT ID_KEY FROM dbo.BS_KqHolidayYear WHERE Holiday_Year=@y AND Holiday_Date=@d", SqlSession.P("@y", year), SqlSession.P("@d", p.HolidayDate));
                            if (existing != null)
                            {
                                db.Exec("UPDATE dbo.BS_KqHolidayYear SET Holiday_Name=@n, Day_Type=@t, Source=@s, User_No=@u, Update_Date=GETDATE() WHERE ID_KEY=@id",
                                    SqlSession.P("@n", p.HolidayName), SqlSession.P("@t", p.DayType), SqlSession.P("@s", source),
                                    SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@id", Att.Int(existing)));
                            }
                            else
                            {
                                db.Exec(@"INSERT INTO dbo.BS_KqHolidayYear(Holiday_Year, Holiday_Date, Holiday_Name, Day_Type, Source, Remark, User_No, Update_Date)
VALUES (@y, @d, @n, @t, @s, NULL, @u, GETDATE())",
                                    SqlSession.P("@y", year), SqlSession.P("@d", p.HolidayDate), SqlSession.P("@n", p.HolidayName), SqlSession.P("@t", p.DayType),
                                    SqlSession.P("@s", source), SqlSession.P("@u", Att.Cut(userNo, 20)));
                            }
                        }

                        // 可选同步：仅把当年放假日的 MM-DD 新增进 KQ_Holiday，不删除、不改名、不改已有项
                        var syncedToCs = 0;
                        if (SyncEnabled(db))
                        {
                            var mmdds = parsed.Where(p => p.DayType == 0).Select(p => p.HolidayDate.Substring(5, 5)).Distinct().ToList();
                            foreach (var mmdd in mmdds)
                            {
                                if (db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Holiday WHERE Holiday_Date=@d", SqlSession.P("@d", mmdd)) == 0)
                                {
                                    var name = parsed.First(p => p.DayType == 0 && p.HolidayDate.EndsWith(mmdd, StringComparison.Ordinal)).HolidayName;
                                    db.Exec("INSERT INTO dbo.KQ_Holiday(Holiday_Date, Holiday_Name) VALUES (@d, @n)", SqlSession.P("@d", mmdd), SqlSession.P("@n", Att.Cut(name, 20)));
                                    syncedToCs++;
                                }
                            }
                        }
                        Att.Audit(db, userNo, "holiday", req.DryRun ? "import-dryrun" : "import", "BS_KqHolidayYear", year.ToString(CultureInfo.InvariantCulture),
                            "beforeYearRows=" + beforeCount, "rows=" + parsed.Count + " mode=" + (isMerge ? "merge" : "replace") + " source=" + source + " syncedToCs=" + syncedToCs,
                            "保存 " + year + " 年年度节假日 " + parsed.Count + " 条" + (syncedToCs > 0 ? "，同步循环假新增 " + syncedToCs + " 条" : string.Empty));
                        db.Commit();
                        return AttResult.Success(new
                        {
                            year = year,
                            dryRun = false,
                            imported = parsed.Count,
                            holidayCount = parsed.Count(p => p.DayType == 0),
                            workdayCount = parsed.Count(p => p.DayType == 1),
                            mode = isMerge ? "merge" : "replace",
                            syncedToCs = syncedToCs,
                            message = "已保存 " + year + " 年年度节假日 " + parsed.Count + " 条",
                        });
                    }
                    catch
                    {
                        db.Rollback();
                        throw;
                    }
                }
                finally
                {
                    Att.ReleaseAppLock(db, "KQ.Holiday." + year);
                }
            }
        }
    }
}
