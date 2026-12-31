using PsnMgr.Bs;
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>考勤日报表（只读，无重算/改单）：分页+去重汇总、单人单日明细、导出与快照数据源。</summary>
    public static class KqReportDaily
    {
        public class ColInfo
        {
            public string Key { get; set; }
            public string Title { get; set; }
            public string Group { get; set; }
        }

        public static List<ColInfo> Columns()
        {
            var list = new List<ColInfo>
            {
                new ColInfo { Key = "personNo", Title = "人员编号", Group = "人员" },
                new ColInfo { Key = "personName", Title = "姓名", Group = "人员" },
                new ColInfo { Key = "deptName", Title = "部门", Group = "人员" },
                new ColInfo { Key = "worktimeDate", Title = "日期", Group = "日期班次" },
                new ColInfo { Key = "ofWeek", Title = "星期", Group = "日期班次" },
                new ColInfo { Key = "classNo", Title = "班次编号", Group = "日期班次" },
                new ColInfo { Key = "className", Title = "班次名称", Group = "日期班次" },
                new ColInfo { Key = "classData", Title = "班次时间", Group = "日期班次" }
            };
            // 刷卡时段合并列（上班/下班）：段1~3 默认显示，段4~5 默认隐藏、列配置可勾选
            for (var i = 1; i <= 5; i++)
                list.Add(new ColInfo { Key = "sect" + i, Title = "段" + i + "到/走", Group = "刷卡时段" });
            for (var i = 1; i <= 5; i++)
            {
                list.Add(new ColInfo { Key = "sect" + i + "InFact", Title = "段" + i + "上班", Group = "五段刷卡" });
                list.Add(new ColInfo { Key = "sect" + i + "OutFact", Title = "段" + i + "下班", Group = "五段刷卡" });
            }
            list.AddRange(new[]
            {
                new ColInfo { Key = "mustWork", Title = "应出勤(时)", Group = "工时" },
                new ColInfo { Key = "factWork", Title = "实出勤(时)", Group = "工时" },
                new ColInfo { Key = "absentWork", Title = "缺勤(时)", Group = "工时" },
                new ColInfo { Key = "leaveHour", Title = "请假(时)", Group = "请假加班" },
                new ColInfo { Key = "leaveName", Title = "假种", Group = "请假加班" },
                new ColInfo { Key = "leaveData", Title = "请假串", Group = "请假加班" },
                new ColInfo { Key = "overtimeHour", Title = "加班(时)", Group = "请假加班" },
                new ColInfo { Key = "overtimeClass", Title = "加班类别", Group = "请假加班" },
                new ColInfo { Key = "lateMinute", Title = "迟到(分)", Group = "迟到早退" },
                new ColInfo { Key = "earlyMinute", Title = "早退(分)", Group = "迟到早退" },
                new ColInfo { Key = "lateData", Title = "迟到串", Group = "迟到早退" },
                new ColInfo { Key = "earlyData", Title = "早退串", Group = "迟到早退" },
                new ColInfo { Key = "reason", Title = "异常原因", Group = "异常" },
                new ColInfo { Key = "brushData", Title = "刷卡串", Group = "原始串" }
            });
            return list;
        }

        public static List<string> DefaultKeys() => new List<string>
        {
            "personNo","personName","deptName","worktimeDate","ofWeek","classNo","className","classData",
            "sect1","sect2","sect3",
            "mustWork","factWork","absentWork","leaveHour","leaveName","overtimeHour","lateMinute","earlyMinute","reason"
        };

        private static string BuildWhere(SqlSession db, string userNo, AttAccountCtx ctx, KqFilterRequest f, DateTime bgn, DateTime end, out Dictionary<string, object> p, out string suffix)
        {
            suffix = KqCommon.Suffix(ctx);
            p = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["@bgn"] = Att.DateText(bgn), ["@end"] = Att.DateText(end) };
            var deptFilter = KqCommon.ResolveDeptFilter(db, userNo, f.DeptId, f.DeptIds, out var allowed, out var unrestricted, out _);
            var where = " d.Worktime_Date BETWEEN @bgn AND @end " + KqCommon.DeptPredicate(deptFilter, unrestricted, "p.Dept_ID", false);
            if (f.PersonId.HasValue && f.PersonId.Value > 0) { where += " AND d.Person_ID=@pid"; p["@pid"] = f.PersonId.Value; }
            if (f.PersonIds != null && f.PersonIds.Count > 0)
                where += " AND d.Person_ID IN (" + string.Join(",", f.PersonIds.Where(x => x > 0).Distinct().Take(10000)) + ")";
            if (!string.IsNullOrWhiteSpace(f.Keyword))
            {
                where += " AND (p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR ISNULL(p.Card_No,'') LIKE @kw)";
                p["@kw"] = "%" + f.Keyword.Trim() + "%";
            }
            if (!string.IsNullOrWhiteSpace(f.ClassNo)) { where += " AND d.Class_No=@cls"; p["@cls"] = f.ClassNo.Trim(); }
            if (f.IncludeDisabled.HasValue && !f.IncludeDisabled.Value) where += " AND ISNULL(kp.Person_State,0)=0";

            var ex = (f.ExceptionType ?? string.Empty).Trim().ToLowerInvariant();
            if (f.OnlyAbnormal && ex.Length == 0) ex = "any";
            switch (ex)
            {
                case "late": where += " AND ISNULL(d.Late_Minute,0)>0"; break;
                case "early": where += " AND ISNULL(d.Early_Minute,0)>0"; break;
                case "absent": where += " AND ISNULL(d.Absent_Work,0)>0"; break;
                case "leave": where += " AND ISNULL(d.Leave_Hour,0)>0"; break;
                case "overtime": where += " AND ISNULL(d.Overtime_Hour,0)>0"; break;
                case "forget": where += " AND (ISNULL(d.Brush_Data,'')='' OR d.Reason LIKE '%漏刷%')"; break;
                case "any": where += " AND (ISNULL(d.Late_Minute,0)>0 OR ISNULL(d.Early_Minute,0)>0 OR ISNULL(d.Absent_Work,0)>0 OR ISNULL(d.Leave_Hour,0)>0 OR ISNULL(d.Overtime_Hour,0)>0)"; break;
            }
            return where;
        }

        private static string BuildBaseSql(string where, string suffix)
        {
            return @"SELECT d.ID_KEY, d.Person_ID, ISNULL(p.Person_No,'') AS Person_No, ISNULL(p.Person_Name,'') AS Person_Name, ISNULL(p.Dept_ID,0) AS Dept_ID, ISNULL(dp.Dept_Name,'') AS Dept_Name, ISNULL(dp.Dept_No,'') AS Dept_No,
 ISNULL(p.Card_No,'') AS CardNo, d.Worktime_Date, ISNULL(d.OfWeek,'') AS OfWeek, ISNULL(d.Class_No,'') AS Class_No, ISNULL(c.Class_Name,'') AS Class_Name, ISNULL(d.Class_Data,'') AS Class_Data,
 ISNULL(d.Sect1_InFact,'') AS Sect1_InFact, ISNULL(d.Sect1_OutFact,'') AS Sect1_OutFact, ISNULL(d.Sect2_InFact,'') AS Sect2_InFact, ISNULL(d.Sect2_OutFact,'') AS Sect2_OutFact,
 ISNULL(d.Sect3_InFact,'') AS Sect3_InFact, ISNULL(d.Sect3_OutFact,'') AS Sect3_OutFact, ISNULL(d.Sect4_InFact,'') AS Sect4_InFact, ISNULL(d.Sect4_OutFact,'') AS Sect4_OutFact,
 ISNULL(d.Sect5_InFact,'') AS Sect5_InFact, ISNULL(d.Sect5_OutFact,'') AS Sect5_OutFact,
 ISNULL(d.Must_Work,0) AS Must_Work, ISNULL(d.Fact_Work,0) AS Fact_Work, ISNULL(d.Absent_Work,0) AS Absent_Work, ISNULL(d.Reason,'') AS Reason,
 ISNULL(d.Leave_Hour,0) AS Leave_Hour, ISNULL(d.Leave_Data,'') AS Leave_Data, ISNULL(d.Leave_Name,'') AS Leave_Name,
 ISNULL(d.Overtime_Hour,0) AS Overtime_Hour, ISNULL(d.Overtime_Class,'') AS Overtime_Class,
 ISNULL(d.Late_Minute,0) AS Late_Minute, ISNULL(d.Late_Data,'') AS Late_Data, ISNULL(d.Early_Minute,0) AS Early_Minute, ISNULL(d.Early_Data,'') AS Early_Data,
 ISNULL(d.Brush_Data,'') AS Brush_Data,
 ROW_NUMBER() OVER (PARTITION BY d.Person_ID, d.Worktime_Date ORDER BY d.ID_KEY DESC) AS _dupRn,
 COUNT(1) OVER (PARTITION BY d.Person_ID, d.Worktime_Date) AS _dupCnt
 FROM dbo.KQ_Daily" + suffix + " d" +
            @" LEFT JOIN dbo.ST_Person p ON p.Person_ID=d.Person_ID
 LEFT JOIN dbo.ST_Department dp ON dp.Dept_ID=p.Dept_ID
 LEFT JOIN dbo.KQ_Class c ON c.Class_No=d.Class_No
 LEFT JOIN dbo.KQ_Person kp ON kp.Person_ID=d.Person_ID
 WHERE " + where;
        }

        public static bool ResolveDailyRange(AttAccountCtx ctx, KqFilterRequest f, out DateTime bgn, out DateTime end, out AttResult err)
        {
            bgn = end = DateTime.MinValue; err = null;
            DateTime accBgn = DateTime.ParseExact(ctx.DateBgn, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            DateTime accEnd = string.IsNullOrWhiteSpace(ctx.DateEnd) ? DateTime.Today : DateTime.ParseExact(ctx.DateEnd, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            string dbgn = f.DateBgn, dend = f.DateEnd;
            if (string.IsNullOrWhiteSpace(dbgn) && string.IsNullOrWhiteSpace(dend))
            {
                if (ctx.AccountFlag == 0)
                {
                    var today = DateTime.Today;
                    var first = new DateTime(today.Year, today.Month, 1);
                    bgn = KqCommon.ClampDate(first, accBgn, accEnd);
                    end = KqCommon.ClampDate(today, accBgn, accEnd);
                    if (end < bgn) { bgn = accBgn; end = KqCommon.ClampDate(accBgn.AddDays(6), accBgn, accEnd); }
                }
                else { bgn = accBgn; end = accEnd; }
                return true;
            }
            if (string.IsNullOrWhiteSpace(dbgn)) dbgn = Att.DateText(accBgn);
            if (string.IsNullOrWhiteSpace(dend)) dend = Att.DateText(accEnd);
            string msg;
            if (!KqCommon.CheckDateRange(dbgn, dend, 366, out bgn, out end, out msg))
            { err = KqCommon.Err(400, "40980", msg, new { code = "40980" }); return false; }
            return true;
        }

        public static AttResult List(string accountHeader, string userNo, KqFilterRequest f, int page, int pageSize)
        {
            page = page <= 0 ? 1 : page; pageSize = pageSize <= 0 ? 50 : (pageSize > 500 ? 500 : pageSize);
            f = f ?? new KqFilterRequest();
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx, "40930", "40932"); if (err != null) return err;
                if (!ResolveDailyRange(ctx, f, out var bgn, out var end, out var rerr)) return rerr;
                var days = (end - bgn).Days + 1;
                if (days > 92 && !f.ConfirmLargeRange)
                    return KqCommon.Err(409, "40980", "查询区间超过 92 天（当前 " + days + " 天），请确认大区间查询后重试", new { needConfirm = true, days, maxDays = 92 });

                var where = BuildWhere(db, userNo, ctx, f, bgn, end, out var p, out var suffix);
                var baseSql = BuildBaseSql(where, suffix);
                var sumRow = db.QueryRows(SummarySql(baseSql), p).FirstOrDefault();
                var total = Att.Int(sumRow["total"]);
                p["@r0"] = (page - 1) * pageSize + 1; p["@r1"] = page * pageSize;
                var pageSql = "SELECT * FROM (SELECT ROW_NUMBER() OVER (ORDER BY b.Dept_No, b.Person_No, b.Worktime_Date, b.ID_KEY) AS _pageRn, b.* FROM (" + baseSql + ") b) p WHERE p._pageRn BETWEEN @r0 AND @r1 ORDER BY p._pageRn";
                var rows = db.QueryRows(pageSql, p).Select(MapReportRow).ToList();
                var meta = BuildMeta(db, ctx, bgn, end, sumRow, suffix, days);
                return AttResult.Success(new { items = rows, total, page, pageSize, summary = BuildSummary(sumRow), meta });
            }
        }

        private static string SummarySql(string baseSql)
        {
            return @"SELECT COUNT(1) AS total,
 SUM(CASE WHEN _dupRn=1 THEN 1 ELSE 0 END) AS personDays,
 COUNT(DISTINCT CASE WHEN _dupRn=1 THEN Person_ID END) AS persons,
 SUM(CASE WHEN _dupRn=1 THEN ISNULL(Must_Work,0) ELSE 0 END) AS mustWork,
 SUM(CASE WHEN _dupRn=1 THEN ISNULL(Fact_Work,0) ELSE 0 END) AS factWork,
 SUM(CASE WHEN _dupRn=1 THEN ISNULL(Absent_Work,0) ELSE 0 END) AS absentWork,
 SUM(CASE WHEN _dupRn=1 THEN ISNULL(Leave_Hour,0) ELSE 0 END) AS leaveHour,
 SUM(CASE WHEN _dupRn=1 THEN ISNULL(Overtime_Hour,0) ELSE 0 END) AS overtimeHour,
 SUM(CASE WHEN _dupRn=1 THEN ISNULL(Late_Minute,0) ELSE 0 END) AS lateMinute,
 SUM(CASE WHEN _dupRn=1 THEN ISNULL(Early_Minute,0) ELSE 0 END) AS earlyMinute,
 SUM(CASE WHEN _dupRn=1 AND ISNULL(Late_Minute,0)>0 THEN 1 ELSE 0 END) AS lateTimes,
 SUM(CASE WHEN _dupRn=1 AND ISNULL(Early_Minute,0)>0 THEN 1 ELSE 0 END) AS earlyTimes,
 SUM(CASE WHEN _dupRn=1 AND Must_Work>0 THEN 1 ELSE 0 END) AS mustWorkPersons,
 SUM(CASE WHEN _dupCnt>1 THEN 1 ELSE 0 END) AS duplicateRows,
 MAX(Worktime_Date) AS maxDate
 FROM (" + baseSql + ") q";
        }

        private static object BuildSummary(Dictionary<string, object> r)
        {
            var dec = 2;
            return new
            {
                mustWork = Math.Round(KqCommon.Dbl(r["mustWork"]), dec),
                factWork = Math.Round(KqCommon.Dbl(r["factWork"]), dec),
                absentWork = Math.Round(KqCommon.Dbl(r["absentWork"]), dec),
                leaveHour = Math.Round(KqCommon.Dbl(r["leaveHour"]), dec),
                overtimeHour = Math.Round(KqCommon.Dbl(r["overtimeHour"]), dec),
                lateMinute = Math.Round(KqCommon.Dbl(r["lateMinute"]), 0),
                earlyMinute = Math.Round(KqCommon.Dbl(r["earlyMinute"]), 0),
                lateTimes = Att.Int(r["lateTimes"]),
                earlyTimes = Att.Int(r["earlyTimes"]),
                persons = Att.Int(r["persons"]),
                personDays = Att.Int(r["personDays"]),
                rows = Att.Int(r["total"]),
                mustWorkPersons = Att.Int(r["mustWorkPersons"]),
                duplicateRows = Att.Int(r["duplicateRows"])
            };
        }

        private static object BuildMeta(SqlSession db, AttAccountCtx ctx, DateTime bgn, DateTime end, Dictionary<string, object> sumRow, string suffix, int days)
        {
            var lastCalc = db.Scalar("SELECT MAX(Finish_Time) FROM dbo.BS_KqCalcJob WHERE Status IN (2,3)");
            var maxDaily = Att.Trim(sumRow["maxDate"]);
            var lastBill = LastBillUpdate(db, suffix, Att.DateText(bgn), Att.DateText(end));
            bool billChangedAfterCalc = false;
            if (!string.IsNullOrWhiteSpace(lastBill))
            {
                DateTime tBill, tCalc;
                var hasCalc = DateTime.TryParse(KqDataQuery.FormatDt(lastCalc), out tCalc);
                if (hasCalc && DateTime.TryParse(lastBill, out tBill)) billChangedAfterCalc = tBill > tCalc;
                else if (!hasCalc && DateTime.TryParse(maxDaily, out var mdt) && DateTime.TryParse(lastBill, out tBill)) billChangedAfterCalc = tBill.Date > mdt.Date;
            }
            string warn = null;
            if (days <= 92 || maxDaily.Length > 0)
            {
                if (maxDaily.Length == 0) warn = "当前条件未查询到日报结果，可能尚未计算或筛选无数据";
                else if (string.CompareOrdinal(maxDaily, Att.DateText(end)) < 0) warn = "日报未计算到 " + Att.DateText(end) + "（当前最大 " + maxDaily + "），结果可能不完整";
            }
            if (billChangedAfterCalc) warn = (string.IsNullOrWhiteSpace(warn) ? "" : warn + "；") + "存在未参与计算的单据变更，请前往每日考勤重算";

            var dec = 2;
            var paramDec = KqCommon.ParamInt(db, "Decimal", 2);
            if (paramDec >= 0 && paramDec <= 4) dec = paramDec;
            return new
            {
                accountCode = ctx.AccountCode,
                accountName = ctx.AccountName,
                accountFlag = ctx.AccountFlag,
                source = ctx.AccountFlag == 0 ? "active" : "history",
                readOnly = ctx.AccountFlag != 0,
                tableName = "KQ_Daily" + suffix,
                schemaVersion = KqCommon.KqReportSchemaVersion,
                dataTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                lastCalcTime = KqDataQuery.FormatDt(lastCalc),
                maxDailyDate = maxDaily,
                lastBillUpdate = lastBill,
                billChangedAfterCalc,
                warning = warn,
                decimals = dec,
                queryDateBgn = Att.DateText(bgn),
                queryDateEnd = Att.DateText(end)
            };
        }

        private static string LastBillUpdate(SqlSession db, string suffix, string bgn, string end)
        {
            var pairs = new[]
            {
                new[] { "KQ_Leave", "Leave_Date" }, new[] { "KQ_SupplyTime", "Supply_Date" }, new[] { "KQ_Overtime", "Over_Date" },
                new[] { "KQ_AdjustClass", "Adjust_Date" }, new[] { "KQ_AdjustRest", "Adjust_Date" }, new[] { "KQ_FillAttend", "Fill_Date" }
            };
            var parts = new List<string>();
            foreach (var pr in pairs)
            {
                var tbl = pr[0] + suffix;
                var colOk = db.ScalarInt("SELECT COUNT(1) FROM sys.columns WHERE object_id=OBJECT_ID('dbo." + tbl + "') AND name IN (@dc, 'Update_Date')",
                    SqlSession.P("@dc", pr[1])) == 2;
                if (colOk) parts.Add("(SELECT CONVERT(varchar(19), MAX(Update_Date), 120) AS T FROM dbo." + tbl + " WHERE CONVERT(varchar(10), " + pr[1] + ", 23) BETWEEN '" + bgn + "' AND '" + end + "')");
            }
            if (parts.Count == 0) return "";
            var v = db.Scalar("SELECT MAX(T) FROM (" + string.Join(" UNION ALL ", parts) + ") u");
            return Att.Trim(v);
        }

        private static string SectRange(Dictionary<string, object> r, int i)
        {
            var inn = Att.Trim(r["Sect" + i + "_InFact"]);
            var outv = Att.Trim(r["Sect" + i + "_OutFact"]);
            if (inn.Length == 0 && outv.Length == 0) return "";
            return (inn.Length > 0 ? inn : "—") + "/" + (outv.Length > 0 ? outv : "—");
        }

        private static Dictionary<string, object> MapReportRow(Dictionary<string, object> r)
        {
            var dupCnt = Att.Int(r["_dupCnt"]); var dupRn = Att.Int(r["_dupRn"]);
            return new Dictionary<string, object>
            {
                ["idKey"] = Att.Int(r["ID_KEY"]),
                ["personId"] = Att.Int(r["Person_ID"]),
                ["personNo"] = Att.Trim(r["Person_No"]),
                ["personName"] = Att.Trim(r["Person_Name"]),
                ["deptId"] = Att.Int(r["Dept_ID"]),
                ["deptName"] = Att.Trim(r["Dept_Name"]),
                ["cardNo"] = Att.Trim(r["CardNo"]),
                ["worktimeDate"] = Att.Trim(r["Worktime_Date"]),
                ["ofWeek"] = Att.Trim(r["OfWeek"]),
                ["classNo"] = Att.Trim(r["Class_No"]),
                ["className"] = Att.Trim(r["Class_Name"]).Length > 0 ? Att.Trim(r["Class_Name"]) : "未排班",
                ["classData"] = Att.Trim(r["Class_Data"]),
                ["sect1"] = SectRange(r, 1), ["sect2"] = SectRange(r, 2), ["sect3"] = SectRange(r, 3), ["sect4"] = SectRange(r, 4), ["sect5"] = SectRange(r, 5),
                ["sect1InFact"] = Att.Trim(r["Sect1_InFact"]), ["sect1OutFact"] = Att.Trim(r["Sect1_OutFact"]),
                ["sect2InFact"] = Att.Trim(r["Sect2_InFact"]), ["sect2OutFact"] = Att.Trim(r["Sect2_OutFact"]),
                ["sect3InFact"] = Att.Trim(r["Sect3_InFact"]), ["sect3OutFact"] = Att.Trim(r["Sect3_OutFact"]),
                ["sect4InFact"] = Att.Trim(r["Sect4_InFact"]), ["sect4OutFact"] = Att.Trim(r["Sect4_OutFact"]),
                ["sect5InFact"] = Att.Trim(r["Sect5_InFact"]), ["sect5OutFact"] = Att.Trim(r["Sect5_OutFact"]),
                ["mustWork"] = Math.Round(KqCommon.Dbl(r["Must_Work"]), 2),
                ["factWork"] = Math.Round(KqCommon.Dbl(r["Fact_Work"]), 2),
                ["absentWork"] = Math.Round(KqCommon.Dbl(r["Absent_Work"]), 2),
                ["leaveHour"] = Math.Round(KqCommon.Dbl(r["Leave_Hour"]), 2),
                ["leaveData"] = Att.Trim(r["Leave_Data"]),
                ["leaveName"] = Att.Trim(r["Leave_Name"]),
                ["overtimeHour"] = Math.Round(KqCommon.Dbl(r["Overtime_Hour"]), 2),
                ["overtimeClass"] = Att.Trim(r["Overtime_Class"]),
                ["lateMinute"] = Math.Round(KqCommon.Dbl(r["Late_Minute"]), 2),
                ["lateData"] = Att.Trim(r["Late_Data"]),
                ["earlyMinute"] = Math.Round(KqCommon.Dbl(r["Early_Minute"]), 2),
                ["earlyData"] = Att.Trim(r["Early_Data"]),
                ["reason"] = Att.Trim(r["Reason"]),
                ["brushData"] = Att.Trim(r["Brush_Data"]),
                ["duplicate"] = dupCnt > 1,
                ["duplicateCount"] = dupCnt,
                ["summaryIncluded"] = dupRn == 1
            };
        }

        public static AttResult PersonDay(string accountHeader, string userNo, int personId, string date)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx, "40930", "40932"); if (err != null) return err;
                if (personId <= 0 || !Att.IsDate(date ?? "", out var dt)) return KqCommon.Err(400, "40980", "personId 与 date(yyyy-MM-dd) 必填且有效");
                var suffix = KqCommon.Suffix(ctx);
                var ds = Att.DateText(dt);
                var where = " d.Worktime_Date=@d AND d.Person_ID=@pid ";
                var baseSql = BuildBaseSql(where, suffix);
                var dailyRows = db.QueryRows("SELECT b.* FROM (" + baseSql + ") b ORDER BY b.ID_KEY DESC",
                    new Dictionary<string, object> { ["@d"] = ds, ["@pid"] = personId }).Select(MapReportRow).ToList();

                var brushStr = dailyRows.Count > 0 ? Att.Trim(dailyRows[0]["brushData"]) : "";
                var brushTokens = (brushStr ?? "").Split(new[] { ' ', '\t', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

                var raw = db.QueryRows("SELECT ID_KEY, Brush_Time, Moc_No, Data_Flag, Card_No, FileName FROM dbo.KQ_Download" + suffix + " WHERE Person_ID=@pid AND Brush_Date=@d ORDER BY Brush_Time, ID_KEY",
                    new Dictionary<string, object> { ["@pid"] = personId, ["@d"] = ds })
                    .Select(r => new { idKey = Att.Int(r["ID_KEY"]), brushTime = Att.Trim(r["Brush_Time"]), mocNo = Att.Trim(r["Moc_No"]), dataFlag = Att.NInt(r["Data_Flag"]), flagText = KqCommon.FlagLabel(r["Data_Flag"]), cardNo = Att.Trim(r["Card_No"]) }).ToList();
                var bc = db.QueryRows("SELECT Brush_Data FROM dbo.KQ_BrushCard" + suffix + " WHERE Person_ID=@pid AND Brush_Date=@d",
                    new Dictionary<string, object> { ["@pid"] = personId, ["@d"] = ds }).Select(r => Att.Trim(r["Brush_Data"])).FirstOrDefault() ?? "";

                var pq = Uri.EscapeDataString(personId.ToString(CultureInfo.InvariantCulture)) + "&date=" + Uri.EscapeDataString(ds);
                return AttResult.Success(new
                {
                    personId,
                    date = ds,
                    items = dailyRows,
                    brushData = brushStr,
                    brushCard = bc,
                    brushTimes = brushTokens,
                    rawDownload = raw,
                    links = new
                    {
                        dailyPage = "/attendance/daily",
                        rawPage = "/attendance/raw",
                        fill = "/attendance/makeup-card?personId=" + pq,
                        leave = "/attendance/leave?personId=" + pq,
                        adjust = "/attendance/adjust?personId=" + pq,
                        rest = "/attendance/makeup?personId=" + pq,
                        overtime = "/attendance/overtime?personId=" + pq
                    }
                });
            }
        }

        public static List<string[]> FetchExportRows(SqlSession db, AttAccountCtx ctx, string userNo, KqFilterRequest f, out List<string> headers, List<Dictionary<string, object>> rawDictOut = null)
        {
            f = f ?? new KqFilterRequest();
            if (!ResolveDailyRange(ctx, f, out var bgn, out var end, out var rerr)) throw new InvalidOperationException(rerr.Message);
            if ((end - bgn).Days + 1 > 366) throw new InvalidOperationException("导出区间不能超过 366 天");
            var where = BuildWhere(db, userNo, ctx, f, bgn, end, out var p, out var suffix);
            var baseSql = BuildBaseSql(where, suffix);
            var rows = db.QueryRows("SELECT b.* FROM (" + baseSql + ") b ORDER BY b.Dept_No, b.Person_No, b.Worktime_Date, b.ID_KEY", p).Select(MapReportRow).ToList();
            var allCols = Columns();
            var keys = ResolveColumnKeys(f.Columns, allCols.Select(c => c.Key).ToList(), DefaultKeys());
            headers = keys.Select(k => allCols.First(c => c.Key == k).Title).ToList();
            var result = new List<string[]>();
            foreach (var row in rows)
            {
                result.Add(keys.Select(k => FormatExportVal(k, row.TryGetValue(k, out var v) ? v : null)).ToArray());
            }
            return result;
        }

        public static string FormatExportVal(string key, object v)
        {
            if (v == null || v == DBNull.Value) return "";
            if (v is double d) return KqCommon.FormatNum(d, 2);
            if (v is float fl) return KqCommon.FormatNum(fl, 2);
            return Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
        }

        public static List<string> ResolveColumnKeys(List<string> requested, List<string> validKeys, List<string> defaults)
        {
            if (requested == null || requested.Count == 0) return new List<string>(defaults);
            var lowerMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in validKeys) lowerMap[k] = k;
            var res = new List<string>();
            foreach (var r in requested)
                if (lowerMap.TryGetValue(r ?? "", out var k) && !res.Contains(k)) res.Add(k);
            return res.Count == 0 ? new List<string>(defaults) : res;
        }
    }
}
