using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>原始刷卡、外进外出、每日考勤、历史考勤只读查询与筛选构造。</summary>
    public static class KqDataQuery
    {
        public static int ClampPageSize(int pageSize, int max = 200) => pageSize <= 0 ? 20 : (pageSize > max ? max : pageSize);
        public static int ClampPage(int page) => page <= 0 ? 1 : page;

        public static string TimesCountExpr(string col)
        {
            return "CASE WHEN ISNULL(LTRIM(RTRIM(" + col + ")), '') = '' THEN 0 ELSE (LEN(LTRIM(RTRIM(" + col + "))) - LEN(REPLACE(LTRIM(RTRIM(" + col + ")), ' ', '')) + 1) END";
        }

        /// <summary>行串折行展示辅助：仅统计个数，不改原串。</summary>
        public static int CountTimes(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            return text.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).Length;
        }

        private static void AddPersonFilter(KqFilterRequest f, string personIdExpr, string personNoExpr, string nameExpr, string cardExpr, ref string where, Dictionary<string, object> p)
        {
            if (f.PersonId.HasValue && f.PersonId.Value > 0) where += " AND " + personIdExpr + "=@personId";
            var pids = f.PersonIds != null && f.PersonIds.Count > 0 ? f.PersonIds : null;
            if (pids != null) where += " AND " + IntIn(pids, personIdExpr);
            if (!string.IsNullOrWhiteSpace(f.CardNo)) where += " AND " + cardExpr + " LIKE @cardNo";
            if (!string.IsNullOrWhiteSpace(f.Keyword))
                where += " AND (" + personNoExpr + " LIKE @kw OR " + nameExpr + " LIKE @kw OR " + cardExpr + " LIKE @kw OR " + cardExpr + " LIKE @kw2)";
            if (f.PersonId.HasValue) p["@personId"] = f.PersonId.Value;
            if (!string.IsNullOrWhiteSpace(f.CardNo)) p["@cardNo"] = "%" + f.CardNo.Trim() + "%";
            if (!string.IsNullOrWhiteSpace(f.Keyword))
            {
                var kw = "%" + f.Keyword.Trim() + "%";
                p["@kw"] = kw; p["@kw2"] = kw;
            }
        }

        private static string IntIn(IEnumerable<int> ids, string expr)
        {
            var list = ids.Where(x => x > 0).Distinct().Take(5000).ToList();
            if (list.Count == 0) return "1=0";
            return expr + " IN (" + string.Join(",", list) + ")";
        }

        public static AttResult ResolveRange(SqlSession db, AttAccountCtx ctx, KqFilterRequest f, int defaultDays, int maxDays,
            bool defaultMonthMode, out DateTime bgn, out DateTime end)
        {
            bgn = end = DateTime.MinValue;
            DateTime accBgn = DateTime.ParseExact(ctx.DateBgn, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            DateTime accEnd = string.IsNullOrWhiteSpace(ctx.DateEnd) ? DateTime.Today.AddYears(5) : DateTime.ParseExact(ctx.DateEnd, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            string dbgn = f.DateBgn, dend = f.DateEnd;
            if (string.IsNullOrWhiteSpace(dbgn) && string.IsNullOrWhiteSpace(dend))
            {
                var today = DateTime.Today;
                if (defaultMonthMode)
                {
                    var first = new DateTime(today.Year, today.Month, 1);
                    bgn = KqCommon.ClampDate(first, accBgn, accEnd);
                    end = KqCommon.ClampDate(today, accBgn, accEnd);
                    if (end < bgn) { bgn = accBgn; end = KqCommon.ClampDate(accBgn.AddDays(defaultDays - 1), accBgn, accEnd); }
                }
                else
                {
                    end = KqCommon.ClampDate(today, accBgn, accEnd);
                    bgn = end.AddDays(-(defaultDays - 1));
                    if (bgn < accBgn) bgn = accBgn;
                }
                return null;
            }
            if (string.IsNullOrWhiteSpace(dbgn)) dbgn = ctx.DateBgn;
            if (string.IsNullOrWhiteSpace(dend)) dend = string.IsNullOrWhiteSpace(ctx.DateEnd) ? DateTime.Today.ToString("yyyy-MM-dd") : ctx.DateEnd;
            string err;
            if (!KqCommon.CheckDateRange(dbgn, dend, maxDays, out bgn, out end, out err))
                return KqCommon.Err(400, "41003", err);
            // 查询区间裁剪到当前账套区间，避免跨账套读取或选定账套外空区间
            if (bgn < accBgn) bgn = accBgn;
            if (end > accEnd) end = accEnd;
            if (end < bgn) return KqCommon.Err(400, "41003", "查询区间与账套区间 " + ctx.DateBgn + " ~ " + (ctx.DateEnd ?? "未指定") + " 无交集");
            return null;
        }

        private static string FlagFilter(KqFilterRequest f)
        {
            var list = KqCommon.ParseIntList(f.DataFlags);
            if (list.Count > 0) return " AND d.Data_Flag IN (" + string.Join(",", list) + ")";
            switch ((f.FlagGroup ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "brush":
                case "card": return " AND d.Data_Flag>=10 AND d.Data_Flag<20";
                case "in": return " AND d.Data_Flag=21";
                case "out": return " AND d.Data_Flag=22";
                case "unidentified":
                case "unknown": return " AND ISNULL(d.Data_Flag,0)<10";
                case "other": return " AND (ISNULL(d.Data_Flag,0)=20 OR d.Data_Flag>22)";
                case "unmatched": return " AND (ISNULL(d.Person_ID,0)<=0 OR p.Person_ID IS NULL)";
            }
            return "";
        }

        private static string RawWhere(SqlSession db, string userNo, AttAccountCtx ctx, KqFilterRequest f, out Dictionary<string, object> p, out string rangeHint)
        {
            rangeHint = null;
            p = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            bgnEnd(f, out DateTime bgn, out DateTime end, out _);
            p["@bgn"] = bgn.ToString("yyyy-MM-dd"); p["@end"] = end.ToString("yyyy-MM-dd");
            var deptFilter = KqCommon.ResolveDeptFilter(db, userNo, f.DeptId, f.DeptIds, out var allowed, out var unrestricted, out var scopeFiltered);
            var where = " d.Brush_Date BETWEEN @bgn AND @end " + KqCommon.DeptPredicate(deptFilter, unrestricted, "p.Dept_ID", true) + FlagFilter(f);
            if (!string.IsNullOrWhiteSpace(f.MocNo))
            {
                var mocs = KqCommon.ParseStrList(f.MocNo);
                if (mocs.Count == 1) { where += " AND d.Moc_No=@mocNo"; p["@mocNo"] = mocs[0]; }
                else if (mocs.Count > 1) where += " AND d.Moc_No IN (" + string.Join(",", mocs.Select(m => "'" + m.Replace("'", "") + "'")) + ")";
            }
            AddPersonFilter(f, "d.Person_ID", "ISNULL(p.Person_No,'')", "ISNULL(p.Person_Name,'')", "ISNULL(d.Card_No,'')", ref where, p);
            rangeHint = ctx.AccountFlag != 0 ? "当前为历史账套（只读，数据来自 History 表）" : null;
            return where;
        }

        private static void bgnEnd(KqFilterRequest f, out DateTime bgn, out DateTime end, out bool defaulted)
        {
            defaulted = string.IsNullOrWhiteSpace(f.DateBgn) && string.IsNullOrWhiteSpace(f.DateEnd);
            DateTime.TryParseExact(f.DateBgn ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out bgn);
            DateTime.TryParseExact(f.DateEnd ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out end);
        }

        private static string BuildRawFrom(string suffix) =>
            " FROM dbo.KQ_Download" + suffix + " d LEFT JOIN dbo.ST_Person p ON p.Person_ID=d.Person_ID LEFT JOIN dbo.ST_Department dp ON dp.Dept_ID=p.Dept_ID LEFT JOIN dbo.ST_MOC m ON m.MOC_No=d.Moc_No";

        private static string RawSelectCols =>
            " d.ID_KEY, d.Person_ID, p.Person_No, p.Person_Name, p.Dept_ID, dp.Dept_Name, d.Card_No, d.Brush_Date, d.Brush_Time, d.Moc_No, m.MOC_Name, d.Data_Flag, d.FileName, d.Is_Falsity, d.Brush_DateTime ";

        public static AttResult RawList(string accountHeader, string userNo, KqFilterRequest f, int page, int pageSize)
        {
            page = ClampPage(page); pageSize = ClampPageSize(pageSize);
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                f = f ?? new KqFilterRequest();
                var rangeErr = ResolveRange(db, ctx, f, 1, 366, false, out var bgn, out var end); if (rangeErr != null) return rangeErr;
                f = CloneWithRange(f, bgn, end);
                var where = RawWhere(db, userNo, ctx, f, out var p, out var hint);
                var from = BuildRawFrom(KqCommon.Suffix(ctx));
                var total = db.ScalarInt("SELECT COUNT(1)" + from + " WHERE " + where, p);
                var r0 = (page - 1) * pageSize + 1; var r1 = page * pageSize;
                p["@r0"] = r0; p["@r1"] = r1;
                var sql = "SELECT * FROM (SELECT ROW_NUMBER() OVER (ORDER BY d.Brush_Date, d.Brush_Time, d.Person_ID, d.ID_KEY) AS _rn," + RawSelectCols + from + " WHERE " + where + ") t WHERE _rn BETWEEN @r0 AND @r1 ORDER BY _rn";
                var rows = db.QueryRows(sql, p).Select(MapRawRow).ToList();
                var summary = RawSummaryData(db, ctx, userNo, f);
                return AttResult.Success(new
                {
                    items = rows,
                    total,
                    page,
                    pageSize,
                    summary,
                    meta = AccountMeta(ctx, "KQ_Download" + KqCommon.Suffix(ctx), hint)
                });
            }
        }

        public static KqFilterRequest CloneWithRange(KqFilterRequest f, DateTime bgn, DateTime end)
        {
            return new KqFilterRequest
            {
                DateBgn = Att.DateText(bgn),
                DateEnd = Att.DateText(end),
                Month = f.Month,
                DeptId = f.DeptId,
                DeptIds = f.DeptIds,
                PersonId = f.PersonId,
                PersonIds = f.PersonIds,
                CardNo = f.CardNo,
                Keyword = f.Keyword,
                MocNo = f.MocNo,
                DataFlags = f.DataFlags,
                FlagGroup = f.FlagGroup,
                ClassNo = f.ClassNo,
                ExceptionType = f.ExceptionType,
                OnlyAbnormal = f.OnlyAbnormal,
                OnlyIncomplete = f.OnlyIncomplete,
                OnlyUncalculated = f.OnlyUncalculated,
                IncludeDisabled = f.IncludeDisabled,
                IncludeUnprocessed = f.IncludeUnprocessed,
                ConfirmLargeRange = f.ConfirmLargeRange,
                Accounts = f.Accounts,
                Columns = f.Columns,
                Format = f.Format,
                ExportMode = f.ExportMode
            };
        }

        private static object MapRawRow(Dictionary<string, object> r)
        {
            var pid = Att.NInt(r["Person_ID"]);
            return new
            {
                idKey = Att.Int(r["ID_KEY"]),
                personId = pid,
                personNo = Att.Trim(r["Person_No"]),
                personName = Att.Trim(r["Person_Name"]),
                deptId = Att.NInt(r["Dept_ID"]),
                deptName = Att.Trim(r["Dept_Name"]),
                cardNo = Att.Trim(r["Card_No"]),
                brushDate = Att.Trim(r["Brush_Date"]),
                brushTime = Att.Trim(r["Brush_Time"]),
                mocNo = Att.Trim(r["Moc_No"]),
                mocName = Att.Trim(r["MOC_Name"]),
                dataFlag = Att.NInt(r["Data_Flag"]),
                flagText = KqCommon.FlagLabel(r["Data_Flag"]),
                fileName = Att.Trim(r["FileName"]),
                source = string.IsNullOrWhiteSpace(Att.Trim(r["FileName"])) ? "服务端导入" : "文件导入",
                isFalsity = Att.Bool(r["Is_Falsity"]),
                matched = pid.HasValue && pid.Value > 0 && r["Person_Name"] != null
            };
        }

        private static object RawSummaryData(SqlSession db, AttAccountCtx ctx, string userNo, KqFilterRequest f)
        {
            var where = RawWhere(db, userNo, ctx, f, out var p, out _);
            var row = db.QueryRows(@"SELECT COUNT(1) AS total, COUNT(DISTINCT d.Person_ID) AS persons,
 SUM(CASE WHEN d.Data_Flag>=10 AND d.Data_Flag<20 THEN 1 ELSE 0 END) AS brushCount,
 SUM(CASE WHEN d.Data_Flag=21 THEN 1 ELSE 0 END) AS inCount,
 SUM(CASE WHEN d.Data_Flag=22 THEN 1 ELSE 0 END) AS outCount,
 SUM(CASE WHEN ISNULL(d.Data_Flag,0)<10 THEN 1 ELSE 0 END) AS unidentifiedCount,
 SUM(CASE WHEN ISNULL(d.Person_ID,0)<=0 OR p.Person_ID IS NULL THEN 1 ELSE 0 END) AS unmatchedCount,
 MAX(CONVERT(varchar(19), d.Brush_DateTime, 120)) AS maxBrushTime" + BuildRawFrom(KqCommon.Suffix(ctx)) + " WHERE " + where, p).FirstOrDefault();
            var total = Att.Int(row["total"]);
            var classified = Att.Int(row["brushCount"]) + Att.Int(row["inCount"]) + Att.Int(row["outCount"]);
            return new
            {
                total,
                persons = Att.Int(row["persons"]),
                brush = Att.Int(row["brushCount"]),
                brushCount = Att.Int(row["brushCount"]),
                inCount = Att.Int(row["inCount"]),
                outCount = Att.Int(row["outCount"]),
                unidentified = Att.Int(row["unidentifiedCount"]),
                unidentifiedCount = Att.Int(row["unidentifiedCount"]),
                otherCount = total - classified - Att.Int(row["unidentifiedCount"]),
                unmatchedCount = Att.Int(row["unmatchedCount"]),
                maxBrushTime = Att.Trim(row["maxBrushTime"])
            };
        }

        public static AttResult RawSummary(string accountHeader, string userNo, KqFilterRequest f)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                f = f ?? new KqFilterRequest();
                var rangeErr = ResolveRange(db, ctx, f, 1, 366, false, out var bgn, out var end); if (rangeErr != null) return rangeErr;
                f = CloneWithRange(f, bgn, end);
                var summary = RawSummaryData(db, ctx, userNo, f);
                return AttResult.Success(summary);
            }
        }

        public static AttResult RawByPerson(string accountHeader, string userNo, int? personId, string cardNo, string date)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                DateTime dt;
                if (!Att.IsDate(date ?? string.Empty, out dt)) return KqCommon.Err(400, "41000", "日期格式须为 yyyy-MM-dd");
                if ((!personId.HasValue || personId.Value <= 0) && string.IsNullOrWhiteSpace(cardNo))
                    return KqCommon.Err(400, "41000", "personId 与 cardNo 至少提供一个");
                var suffix = KqCommon.Suffix(ctx);
                var dStr = Att.DateText(dt);
                var p = new Dictionary<string, object> { ["@d"] = dStr };
                var cond = personId.HasValue && personId.Value > 0 ? "d.Person_ID=@pid" : "d.Card_No=@card";
                if (personId.HasValue && personId.Value > 0) p["@pid"] = personId.Value; else p["@card"] = cardNo.Trim();
                var raw = db.QueryRows("SELECT " + RawSelectCols + BuildRawFrom(suffix) + " WHERE " + cond + " AND d.Brush_Date=@d ORDER BY d.Brush_Time, d.ID_KEY", p).Select(MapRawRow).ToList();
                var brushRow = db.QueryRows("SELECT TOP 1 Brush_Data FROM dbo.KQ_BrushCard" + suffix + " b WHERE " + (personId.HasValue && personId.Value > 0 ? "b.Person_ID=@pid2" : "b.Card_No=@card2") + " AND b.Brush_Date=@d2", new Dictionary<string, object> { ["@pid2"] = personId ?? 0, ["@card2"] = cardNo ?? "", ["@d2"] = dStr }).FirstOrDefault();
                var inOut = db.QueryRows("SELECT TOP 1 Data_In, Data_Out FROM dbo.KQ_InOutData" + suffix + " io WHERE " + (personId.HasValue && personId.Value > 0 ? "io.Person_ID=@pid3" : "io.Card_No=@card3") + " AND io.Brush_Date=@d3", new Dictionary<string, object> { ["@pid3"] = personId ?? 0, ["@card3"] = cardNo ?? "", ["@d3"] = dStr }).FirstOrDefault();
                return AttResult.Success(new
                {
                    personId = personId ?? 0,
                    cardNo = cardNo ?? "",
                    date = dStr,
                    items = raw,
                    brushData = brushRow != null ? Att.Trim(brushRow["Brush_Data"]) : "",
                    dataIn = inOut != null ? Att.Trim(inOut["Data_In"]) : "",
                    dataOut = inOut != null ? Att.Trim(inOut["Data_Out"]) : ""
                });
            }
        }

        private static string InOutWhere(SqlSession db, string userNo, AttAccountCtx ctx, KqFilterRequest f, out Dictionary<string, object> p)
        {
            p = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            bgnEnd(f, out var bgn, out var end, out _);
            p["@bgn"] = Att.DateText(bgn); p["@end"] = Att.DateText(end);
            var deptFilter = KqCommon.ResolveDeptFilter(db, userNo, f.DeptId, f.DeptIds, out var allowed, out var unrestricted, out _);
            var inCnt = TimesCountExpr("t.Data_In");
            var outCnt = TimesCountExpr("t.Data_Out");
            var where = " t.Brush_Date BETWEEN @bgn AND @end " + KqCommon.DeptPredicate(deptFilter, unrestricted, "p.Dept_ID", false);
            if (f.OnlyIncomplete) where += " AND (" + inCnt + "=0 OR " + outCnt + "=0)";
            if (f.FlagGroup == "inOnly") where += " AND " + inCnt + ">0 AND " + outCnt + "=0";
            if (f.FlagGroup == "outOnly") where += " AND " + outCnt + ">0 AND " + inCnt + "=0";
            if (f.FlagGroup == "multiOut") where += " AND " + outCnt + ">1";
            AddPersonFilter(f, "t.Person_ID", "ISNULL(p.Person_No,'')", "ISNULL(p.Person_Name,'')", "ISNULL(t.Card_No,'')", ref where, p);
            return where;
        }

        private static string BuildInOutFrom(string suffix) =>
            " FROM dbo.KQ_InOutData" + suffix + " t LEFT JOIN dbo.ST_Person p ON p.Person_ID=t.Person_ID LEFT JOIN dbo.ST_Department dp ON dp.Dept_ID=p.Dept_ID";

        public static AttResult InOutList(string accountHeader, string userNo, KqFilterRequest f, int page, int pageSize)
        {
            page = ClampPage(page); pageSize = ClampPageSize(pageSize);
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                f = f ?? new KqFilterRequest();
                var rangeErr = ResolveRange(db, ctx, f, 7, 366, false, out var bgn, out var end); if (rangeErr != null) return rangeErr;
                f = CloneWithRange(f, bgn, end);
                var from = BuildInOutFrom(KqCommon.Suffix(ctx));
                var where = InOutWhere(db, userNo, ctx, f, out var p);
                var total = db.ScalarInt("SELECT COUNT(1)" + from + " WHERE " + where, p);
                p["@r0"] = (page - 1) * pageSize + 1; p["@r1"] = page * pageSize;
                var inCnt = TimesCountExpr("t.Data_In"); var outCnt = TimesCountExpr("t.Data_Out");
                var cols = " t.ID_KEY, t.Person_ID, p.Person_No, p.Person_Name, p.Dept_ID, dp.Dept_Name, t.Card_No, t.Brush_Date, t.Data_In, t.Data_Out, (" + inCnt + ") AS InCount, (" + outCnt + ") AS OutCount ";
                var rows = db.QueryRows("SELECT * FROM (SELECT ROW_NUMBER() OVER (ORDER BY t.Brush_Date, t.Person_ID, t.ID_KEY) AS _rn," + cols + from + " WHERE " + where + ") x WHERE _rn BETWEEN @r0 AND @r1 ORDER BY _rn", p)
                    .Select(MapInOutRow).ToList();
                var summary = InOutSummaryData(db, userNo, ctx, f);
                return AttResult.Success(new
                {
                    items = rows,
                    total,
                    page,
                    pageSize,
                    summary,
                    meta = AccountMeta(ctx, "KQ_InOutData" + KqCommon.Suffix(ctx), null)
                });
            }
        }

        private static object MapInOutRow(Dictionary<string, object> r)
        {
            var inCount = Att.Int(r["InCount"]); var outCount = Att.Int(r["OutCount"]);
            var incomplete = inCount == 0 || outCount == 0;
            var pairHint = incomplete ? (inCount == 0 && outCount == 0 ? "无进出时刻" : (inCount == 0 ? "缺外进时刻" : "缺外出时刻")) : (inCount != outCount ? "进出次数不等" : "");
            return new
            {
                idKey = Att.Int(r["ID_KEY"]),
                personId = Att.NInt(r["Person_ID"]),
                personNo = Att.Trim(r["Person_No"]),
                personName = Att.Trim(r["Person_Name"]),
                deptId = Att.NInt(r["Dept_ID"]),
                deptName = Att.Trim(r["Dept_Name"]),
                cardNo = Att.Trim(r["Card_No"]),
                brushDate = Att.Trim(r["Brush_Date"]),
                dataIn = Att.Trim(r["Data_In"]),
                dataOut = Att.Trim(r["Data_Out"]),
                inCount,
                outCount,
                totalCount = inCount + outCount,
                incomplete,
                pairHint,
                abnormalHint = pairHint
            };
        }

        private static object InOutSummaryData(SqlSession db, string userNo, AttAccountCtx ctx, KqFilterRequest f)
        {
            var where = InOutWhere(db, userNo, ctx, f, out var p);
            var inCnt = TimesCountExpr("t.Data_In"); var outCnt = TimesCountExpr("t.Data_Out");
            var row = db.QueryRows("SELECT COUNT(1) AS total, COUNT(DISTINCT t.Person_ID) AS persons, COUNT(DISTINCT CASE WHEN " + outCnt + ">1 THEN t.Person_ID END) AS multiOutPersons, SUM(CASE WHEN " + inCnt + "=0 OR " + outCnt + "=0 THEN 1 ELSE 0 END) AS incomplete, SUM(" + inCnt + ") AS inTimes, SUM(" + outCnt + ") AS outTimes" + BuildInOutFrom(KqCommon.Suffix(ctx)) + " WHERE " + where, p).FirstOrDefault();
            var incomplete = Att.Int(row["incomplete"]);
            return new
            {
                total = Att.Int(row["total"]),
                count = Att.Int(row["total"]),
                persons = Att.Int(row["persons"]),
                multiOutPersons = Att.Int(row["multiOutPersons"]),
                incomplete,
                incompleteRows = incomplete,
                inTimes = Att.Int(row["inTimes"]),
                outTimes = Att.Int(row["outTimes"]),
                totalTimes = Att.Int(row["inTimes"]) + Att.Int(row["outTimes"])
            };
        }

        public static AttResult InOutSummary(string accountHeader, string userNo, KqFilterRequest f)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                f = f ?? new KqFilterRequest();
                var rangeErr = ResolveRange(db, ctx, f, 7, 366, false, out var bgn, out var end); if (rangeErr != null) return rangeErr;
                f = CloneWithRange(f, bgn, end);
                return AttResult.Success(InOutSummaryData(db, userNo, ctx, f));
            }
        }

        /* ==================== 每日考勤 ==================== */

        public const string DailySelectCols =
            " d.ID_KEY, d.Person_ID, p.Person_No, p.Person_Name, p.Dept_ID, dp.Dept_Name, p.Card_No, d.Worktime_Date, d.OfWeek, d.Class_No, c.Class_Name, d.Class_Data," +
            " d.Sect1_InFact, d.Sect1_OutFact, d.Sect2_InFact, d.Sect2_OutFact, d.Sect3_InFact, d.Sect3_OutFact, d.Sect4_InFact, d.Sect4_OutFact, d.Sect5_InFact, d.Sect5_OutFact," +
            " d.Must_Work, d.Fact_Work, d.Absent_Work, d.Reason, d.Leave_Hour, d.Leave_Data, d.Leave_Name, d.Overtime_Hour, d.Overtime_Class, d.Late_Minute, d.Late_Data, d.Early_Minute, d.Early_Data, d.Brush_Data ";

        private static string DailyFrom(string suffix) =>
            " FROM dbo.KQ_Daily" + suffix + " d LEFT JOIN dbo.ST_Person p ON p.Person_ID=d.Person_ID LEFT JOIN dbo.ST_Department dp ON dp.Dept_ID=p.Dept_ID LEFT JOIN dbo.KQ_Class c ON c.Class_No=d.Class_No";

        private static string DailyExtraFilter(KqFilterRequest f, bool isUncalculated)
        {
            if (isUncalculated) return "";
            var w = "";
            if (!string.IsNullOrWhiteSpace(f.ClassNo)) w += " AND d.Class_No=@classNo";
            var ex = (f.ExceptionType ?? string.Empty).Trim().ToLowerInvariant();
            if (f.OnlyAbnormal && string.IsNullOrEmpty(ex)) ex = "any";
            switch (ex)
            {
                case "late": w += " AND ISNULL(d.Late_Minute,0)>0"; break;
                case "early": w += " AND ISNULL(d.Early_Minute,0)>0"; break;
                case "absent": w += " AND ISNULL(d.Absent_Work,0)>0"; break;
                case "leave": w += " AND ISNULL(d.Leave_Hour,0)>0"; break;
                case "overtime": w += " AND ISNULL(d.Overtime_Hour,0)>0"; break;
                case "forget": w += " AND (d.Brush_Data IS NULL OR LTRIM(RTRIM(d.Brush_Data))='' OR d.Reason LIKE '%漏刷%')"; break;
                case "any": w += " AND (ISNULL(d.Late_Minute,0)>0 OR ISNULL(d.Early_Minute,0)>0 OR ISNULL(d.Absent_Work,0)>0 OR ISNULL(d.Leave_Hour,0)>0 OR ISNULL(d.Overtime_Hour,0)>0)"; break;
            }
            return w;
        }

        public static AttResult DailyList(string accountHeader, string userNo, KqFilterRequest f, int page, int pageSize)
        {
            page = ClampPage(page); pageSize = ClampPageSize(pageSize);
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                f = f ?? new KqFilterRequest();
                var rangeErr = ResolveRange(db, ctx, f, 7, 92, false, out var bgn, out var end); if (rangeErr != null) return rangeErr;
                f = CloneWithRange(f, bgn, end);
                var deptFilter = KqCommon.ResolveDeptFilter(db, userNo, f.DeptId, f.DeptIds, out var allowed, out var unrestricted, out _);
                var p = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["@bgn"] = Att.DateText(bgn), ["@end"] = Att.DateText(end) };
                string where = " d.Worktime_Date BETWEEN @bgn AND @end " + KqCommon.DeptPredicate(deptFilter, unrestricted, "p.Dept_ID", false);
                AddPersonFilter(f, "d.Person_ID", "ISNULL(p.Person_No,'')", "ISNULL(p.Person_Name,'')", "ISNULL(p.Card_No,'')", ref where, p);

                int total;
                string sql;
                if (f.OnlyUncalculated)
                {
                    var from = UncomputedFrom(Att.DateText(bgn), Att.DateText(end), ctx, deptFilter, unrestricted, userNo, f);
                    total = db.ScalarInt("SELECT COUNT(1)" + from, p);
                    p["@r0"] = (page - 1) * pageSize + 1; p["@r1"] = page * pageSize;
                    sql = "SELECT * FROM (SELECT ROW_NUMBER() OVER (ORDER BY u.Worktime_Date, u.Person_ID) AS _rn, u.Person_ID, u.Worktime_Date, u.Person_No, u.Person_Name, u.Dept_ID, u.Dept_Name, u.Card_No" + from + ") x WHERE _rn BETWEEN @r0 AND @r1 ORDER BY _rn";
                    var rows = db.QueryRows(sql, p).Select(r => MapDailyRow(r, false)).ToList();
                    var summary = DailySummaryData(db, ctx, userNo, f, bgn, end);
                    return AttResult.Success(new { items = rows, total, page, pageSize, summary, meta = DailyMeta(db, ctx) });
                }

                where += DailyExtraFilter(f, false);
                if (f.IncludeDisabled.HasValue && !f.IncludeDisabled.Value) where += " AND ISNULL(kp.Person_State,0)=0";
                var fromSql = DailyFrom(KqCommon.Suffix(ctx)) + " LEFT JOIN dbo.KQ_Person kp ON kp.Person_ID=d.Person_ID";
                total = db.ScalarInt("SELECT COUNT(1)" + fromSql + " WHERE " + where, p);
                p["@r0"] = (page - 1) * pageSize + 1; p["@r1"] = page * pageSize;
                var orderBy = " ORDER BY dp.Dept_No, p.Person_No, d.Worktime_Date, d.ID_KEY";
                // ROW_NUMBER 排序引用输出别名在部分兼容级别不可用，改用内层列表达式
                orderBy = " ORDER BY ISNULL(dp.Dept_No,''), ISNULL(p.Person_No,''), d.Worktime_Date, d.ID_KEY";
                sql = "SELECT * FROM (SELECT ROW_NUMBER() OVER(" + orderBy + ") AS _rn," + DailySelectCols + fromSql + " WHERE " + where + ") x WHERE _rn BETWEEN @r0 AND @r1 ORDER BY _rn";
                var list = db.QueryRows(sql, p).Select(r => MapDailyRow(r, true)).ToList();
                var sum = DailySummaryData(db, ctx, userNo, f, bgn, end);
                return AttResult.Success(new { items = list, total, page, pageSize, summary = sum, meta = DailyMeta(db, ctx) });
            }
        }

        /// <summary>未计算人日的完整 FROM 子句（别名为 u）：u.Person_ID, u.Worktime_Date, u.Person_No, u.Person_Name, u.Dept_ID, u.Dept_Name, u.Card_No。</summary>
        public static string UncomputedFrom(string bgnText, string endText, AttAccountCtx ctx, List<int> deptFilter, bool unrestricted, string userNo, KqFilterRequest f)
        {
            var dates = new List<string>();
            var cur = DateTime.ParseExact(bgnText, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var last = DateTime.ParseExact(endText, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            while (cur <= last)
            {
                dates.Add("SELECT '" + Att.DateText(cur) + "' AS Worktime_Date");
                cur = cur.AddDays(1);
            }
            if (dates.Count == 0) dates.Add("SELECT '" + bgnText + "' AS Worktime_Date");
            var personWhere = " ISNULL(p.Is_Del,0)=0 " + KqCommon.DeptPredicate(deptFilter, unrestricted, "p.Dept_ID", false);
            if (f != null && f.IncludeDisabled.HasValue && !f.IncludeDisabled.Value) personWhere += " AND ISNULL(p.Person_State,0)=0";
            var dateSql = string.Join(" UNION ALL ", dates);
            return @" FROM (
  SELECT pp.Person_ID, dt.Worktime_Date, pp.Person_No, pp.Person_Name, pp.Dept_ID, pp.Dept_Name, pp.Card_No
  FROM (
    SELECT p.Person_ID, p.Person_No, p.Person_Name, p.Dept_ID, dp.Dept_Name, p.Card_No
    FROM dbo.ST_Person p LEFT JOIN dbo.ST_Department dp ON dp.Dept_ID=p.Dept_ID
    WHERE " + personWhere + @"
  ) pp CROSS JOIN (" + dateSql + @") dt
  WHERE NOT EXISTS (SELECT 1 FROM dbo.KQ_Daily" + KqCommon.Suffix(ctx) + " d WHERE d.Person_ID=pp.Person_ID AND d.Worktime_Date=dt.Worktime_Date)" + ") u ";
        }

        private static object MapDailyRow(Dictionary<string, object> r, bool hasDaily)
        {
            if (!hasDaily)
            {
                return new
                {
                    idKey = 0,
                    personId = Att.Int(r["Person_ID"]),
                    personNo = Att.Trim(r["Person_No"]),
                    personName = Att.Trim(r["Person_Name"]),
                    deptId = Att.NInt(r["Dept_ID"]),
                    deptName = Att.Trim(r["Dept_Name"]),
                    cardNo = Att.Trim(r["Card_No"]),
                    worktimeDate = Att.Trim(r["Worktime_Date"]),
                    ofWeek = "",
                    classNo = "",
                    className = "未计算",
                    classData = "",
                    mustWork = 0.0, factWork = 0.0, absentWork = 0.0,
                    leaveHour = 0.0, overtimeHour = 0.0, lateMinute = 0.0, earlyMinute = 0.0,
                    lateData = "", earlyData = "", leaveData = "", leaveName = "", overtimeClass = "", reason = "", brushData = "",
                    sect1InFact = "", sect1OutFact = "", sect2InFact = "", sect2OutFact = "", sect3InFact = "", sect3OutFact = "",
                    sect4InFact = "", sect4OutFact = "", sect5InFact = "", sect5OutFact = "",
                    hasDaily = false,
                    calculated = false
                };
            }
            return MapDailyCalculated(r);
        }

        public static object MapDailyCalculated(Dictionary<string, object> r)
        {
            return new
            {
                idKey = Att.Int(r["ID_KEY"]),
                personId = Att.NInt(r["Person_ID"]),
                personNo = Att.Trim(r["Person_No"]),
                personName = Att.Trim(r["Person_Name"]),
                deptId = Att.NInt(r["Dept_ID"]),
                deptName = Att.Trim(r["Dept_Name"]),
                cardNo = Att.Trim(r["Card_No"]),
                worktimeDate = Att.Trim(r["Worktime_Date"]),
                ofWeek = Att.Trim(r["OfWeek"]),
                classNo = Att.Trim(r["Class_No"]),
                className = Att.Trim(r["Class_Name"]),
                classData = Att.Trim(r["Class_Data"]),
                sect1InFact = Att.Trim(r["Sect1_InFact"]),
                sect1OutFact = Att.Trim(r["Sect1_OutFact"]),
                sect2InFact = Att.Trim(r["Sect2_InFact"]),
                sect2OutFact = Att.Trim(r["Sect2_OutFact"]),
                sect3InFact = Att.Trim(r["Sect3_InFact"]),
                sect3OutFact = Att.Trim(r["Sect3_OutFact"]),
                sect4InFact = Att.Trim(r["Sect4_InFact"]),
                sect4OutFact = Att.Trim(r["Sect4_OutFact"]),
                sect5InFact = Att.Trim(r["Sect5_InFact"]),
                sect5OutFact = Att.Trim(r["Sect5_OutFact"]),
                mustWork = KqCommon.Dbl(r["Must_Work"]),
                factWork = KqCommon.Dbl(r["Fact_Work"]),
                absentWork = KqCommon.Dbl(r["Absent_Work"]),
                reason = Att.Trim(r["Reason"]),
                leaveHour = KqCommon.Dbl(r["Leave_Hour"]),
                leaveData = Att.Trim(r["Leave_Data"]),
                leaveName = Att.Trim(r["Leave_Name"]),
                overtimeHour = KqCommon.Dbl(r["Overtime_Hour"]),
                overtimeClass = Att.Trim(r["Overtime_Class"]),
                lateMinute = KqCommon.Dbl(r["Late_Minute"]),
                lateData = Att.Trim(r["Late_Data"]),
                earlyMinute = KqCommon.Dbl(r["Early_Minute"]),
                earlyData = Att.Trim(r["Early_Data"]),
                brushData = Att.Trim(r["Brush_Data"]),
                hasDaily = true,
                calculated = true
            };
        }

        private static object DailySummaryData(SqlSession db, AttAccountCtx ctx, string userNo, KqFilterRequest f, DateTime bgn, DateTime end)
        {
            var deptFilter = KqCommon.ResolveDeptFilter(db, userNo, f.DeptId, f.DeptIds, out var allowed, out var unrestricted, out _);
            var p = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["@bgn"] = Att.DateText(bgn), ["@end"] = Att.DateText(end) };
            var where = " d.Worktime_Date BETWEEN @bgn AND @end " + KqCommon.DeptPredicate(deptFilter, unrestricted, "p.Dept_ID", false);
            AddPersonFilter(f, "d.Person_ID", "ISNULL(p.Person_No,'')", "ISNULL(p.Person_Name,'')", "ISNULL(p.Card_No,'')", ref where, p);
            var exWhere = where + DailyExtraFilter(f, false);
            var row = db.QueryRows(@"SELECT COUNT(1) AS rowsCount, COUNT(DISTINCT d.Person_ID) AS persons,
 SUM(ISNULL(d.Must_Work,0)) AS mustWork, SUM(ISNULL(d.Fact_Work,0)) AS factWork, SUM(ISNULL(d.Absent_Work,0)) AS absentWork,
 SUM(ISNULL(d.Leave_Hour,0)) AS leaveHour, SUM(ISNULL(d.Overtime_Hour,0)) AS overtimeHour,
 SUM(ISNULL(d.Late_Minute,0)) AS lateMinute, SUM(ISNULL(d.Early_Minute,0)) AS earlyMinute,
 SUM(CASE WHEN ISNULL(d.Late_Minute,0)>0 THEN 1 ELSE 0 END) AS lateTimes,
 SUM(CASE WHEN ISNULL(d.Early_Minute,0)>0 THEN 1 ELSE 0 END) AS earlyTimes,
 SUM(CASE WHEN ISNULL(d.Absent_Work,0)>0 OR ISNULL(d.Late_Minute,0)>0 OR ISNULL(d.Early_Minute,0)>0 THEN 1 ELSE 0 END) AS abnormalCount
" + DailyFrom(KqCommon.Suffix(ctx)) + " WHERE " + exWhere, p).FirstOrDefault();

            var personCountRow = db.QueryRows("SELECT COUNT(1) AS c FROM dbo.ST_Person p WHERE ISNULL(p.Is_Del,0)=0" + KqCommon.DeptPredicate(deptFilter, unrestricted, "p.Dept_ID", false)).FirstOrDefault();
            var days = (end - bgn).Days + 1;
            var expectedPersonDays = Att.Int(personCountRow["c"]) * days;
            var actualRows = Att.Int(row["rowsCount"]);
            var uncomputed = Math.Max(0, expectedPersonDays - actualRows);

            return new
            {
                rows = actualRows,
                personDays = actualRows,
                persons = Att.Int(row["persons"]),
                mustWork = KqCommon.Dbl(row["mustWork"]),
                factWork = KqCommon.Dbl(row["factWork"]),
                absentWork = KqCommon.Dbl(row["absentWork"]),
                leaveHour = KqCommon.Dbl(row["leaveHour"]),
                overtimeHour = KqCommon.Dbl(row["overtimeHour"]),
                lateMinute = KqCommon.Dbl(row["lateMinute"]),
                earlyMinute = KqCommon.Dbl(row["earlyMinute"]),
                lateTimes = Att.Int(row["lateTimes"]),
                earlyTimes = Att.Int(row["earlyTimes"]),
                abnormal = Att.Int(row["abnormalCount"]),
                abnormalCount = Att.Int(row["abnormalCount"]),
                uncomputed,
                uncomputedEstimate = true,
                expectedPersonDays
            };
        }

        public static object DailyMeta(SqlSession db, AttAccountCtx ctx)
        {
            var lastCalc = db.Scalar("SELECT MAX(Finish_Time) FROM dbo.BS_KqCalcJob WHERE Status IN (2,3)");
            var maxDate = db.Scalar("SELECT MAX(Worktime_Date) FROM dbo.KQ_Daily" + KqCommon.Suffix(ctx));
            return new
            {
                accountCode = ctx.AccountCode,
                accountName = ctx.AccountName,
                accountFlag = ctx.AccountFlag,
                source = ctx.AccountFlag == 0 ? "active" : "history",
                readOnly = ctx.AccountFlag != 0,
                dateBgn = ctx.DateBgn,
                dateEnd = ctx.DateEnd,
                tableName = "KQ_Daily" + KqCommon.Suffix(ctx),
                lastCalcTime = FormatDt(lastCalc),
                maxDailyDate = Att.Trim(maxDate),
                schemaVersion = KqCommon.KqReportSchemaVersion,
                dataTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };
        }

        public static string FormatDt(object value)
        {
            if (value == null || value == DBNull.Value) return "";
            if (value is DateTime dt) return dt.ToString("yyyy-MM-dd HH:mm:ss");
            return Att.Trim(value);
        }

        public static object AccountMeta(AttAccountCtx ctx, string tableName, string hint)
        {
            return new
            {
                accountCode = ctx.AccountCode,
                accountName = ctx.AccountName,
                accountFlag = ctx.AccountFlag,
                accountFlagText = Att.FlagText(ctx.AccountFlag),
                source = ctx.AccountFlag == 0 ? "active" : "history",
                readOnly = ctx.AccountFlag != 0,
                dateBgn = ctx.DateBgn,
                dateEnd = ctx.DateEnd,
                tableName,
                hint = hint ?? "",
                schemaVersion = KqCommon.KqReportSchemaVersion
            };
        }

        public static AttResult DailySummary(string accountHeader, string userNo, KqFilterRequest f)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                f = f ?? new KqFilterRequest();
                var rangeErr = ResolveRange(db, ctx, f, 7, 92, false, out var bgn, out var end); if (rangeErr != null) return rangeErr;
                f = CloneWithRange(f, bgn, end);
                return AttResult.Success(new { summary = DailySummaryData(db, ctx, userNo, f, bgn, end), meta = DailyMeta(db, ctx) });
            }
        }

        /* ==================== 历史考勤 ==================== */

        public static AttResult HistoryAccounts(string userNo)
        {
            using (var db = KqCommon.OpenDb())
            {
                var rows = db.QueryRows(@"SELECT Account_Code, Account_Name, Account_Flag,
 CONVERT(varchar(10), Date_Bgn, 23) AS Date_Bgn, CONVERT(varchar(10), Date_End, 23) AS Date_End
 FROM dbo.KQ_Account WHERE Account_Flag IN (1,2) ORDER BY Account_Code DESC")
                    .Select(r => new
                    {
                        accountCode = Att.Trim(r["Account_Code"]),
                        accountName = Att.Trim(r["Account_Name"]),
                        accountFlag = Att.Int(r["Account_Flag"]),
                        flagText = Att.FlagText(Att.Int(r["Account_Flag"])),
                        dateBgn = Att.Trim(r["Date_Bgn"]),
                        dateEnd = Att.Trim(r["Date_End"]),
                        readOnly = true
                    }).ToList();
                return AttResult.Success(new { items = rows, total = rows.Count });
            }
        }

        public static AttResult HistoryDaily(string accountHeader, string userNo, KqFilterRequest f, int page, int pageSize)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                if (ctx.AccountFlag == 0)
                    return KqCommon.Err(409, "41010", "该账套未结转，请使用每日考勤", new { accountCode = ctx.AccountCode, switchUrl = "/attendance/daily" });
                if (db.ScalarInt("SELECT COUNT(1) FROM sys.objects WHERE object_id=OBJECT_ID('dbo.KQ_DailyHistory') AND type='U'") == 0)
                    return KqCommon.Err(404, "41011", "结转未完成或未启用 History 表");
                f = f ?? new KqFilterRequest();
                var rangeErr = ResolveRange(db, ctx, f, 31, 366, false, out var bgn, out var end); if (rangeErr != null) return rangeErr;
                if (ctx.DateBgn != null && Att.IsDate(ctx.DateBgn, out var ab)) bgn = bgn < ab ? ab : bgn;
                if (!string.IsNullOrWhiteSpace(ctx.DateEnd) && Att.IsDate(ctx.DateEnd, out var ae)) end = end > ae ? ae : end;
                f = CloneWithRange(f, bgn, end);
                var r = DailyListInternal(db, ctx, userNo, f, page, pageSize);
                return r;
            }
        }

        private static AttResult DailyListInternal(SqlSession db, AttAccountCtx ctx, string userNo, KqFilterRequest f, int page, int pageSize)
        {
            page = ClampPage(page); pageSize = ClampPageSize(pageSize);
            var deptFilter = KqCommon.ResolveDeptFilter(db, userNo, f.DeptId, f.DeptIds, out var allowed, out var unrestricted, out _);
            var p = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["@bgn"] = f.DateBgn, ["@end"] = f.DateEnd };
            var where = " d.Worktime_Date BETWEEN @bgn AND @end " + KqCommon.DeptPredicate(deptFilter, unrestricted, "p.Dept_ID", false);
            AddPersonFilter(f, "d.Person_ID", "ISNULL(p.Person_No,'')", "ISNULL(p.Person_Name,'')", "ISNULL(p.Card_No,'')", ref where, p);
            where += DailyExtraFilter(f, false);
            var from = DailyFrom(KqCommon.Suffix(ctx));
            var total = db.ScalarInt("SELECT COUNT(1)" + from + " WHERE " + where, p);
            p["@r0"] = (page - 1) * pageSize + 1; p["@r1"] = page * pageSize;
            var sql = "SELECT * FROM (SELECT ROW_NUMBER() OVER(ORDER BY ISNULL(dp.Dept_No,''), ISNULL(p.Person_No,''), d.Worktime_Date, d.ID_KEY) AS _rn," + DailySelectCols + from + " WHERE " + where + ") x WHERE _rn BETWEEN @r0 AND @r1 ORDER BY _rn";
            var items = db.QueryRows(sql, p).Select(r => MapDailyRow(r, true)).ToList();
            var meta = AccountMeta(ctx, "KQ_Daily" + KqCommon.Suffix(ctx), "历史考勤只读视图，与 CS 换账套查询一致");
            return AttResult.Success(new { items, total, page, pageSize, summary = DailySummaryData(db, ctx, userNo, f, DateTime.ParseExact(f.DateBgn, "yyyy-MM-dd", CultureInfo.InvariantCulture), DateTime.ParseExact(f.DateEnd, "yyyy-MM-dd", CultureInfo.InvariantCulture)), meta });
        }

        public static AttResult HistoryPersonDay(string accountHeader, string userNo, int personId, string date)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                if (ctx.AccountFlag == 0) return KqCommon.Err(409, "41010", "该账套未结转，请使用每日考勤");
                if (personId <= 0 || !Att.IsDate(date ?? "", out var dt)) return KqCommon.Err(400, "41000", "personId 与 date(yyyy-MM-dd) 必填且有效");
                var suffix = "History";
                var p = new Dictionary<string, object> { ["@pid"] = personId, ["@d"] = Att.DateText(dt) };
                var daily = db.QueryRows("SELECT " + DailySelectCols + DailyFrom(suffix) + " WHERE d.Person_ID=@pid AND d.Worktime_Date=@d ORDER BY d.ID_KEY", p).Select(r => MapDailyRow(r, true)).ToList();
                var brushCard = db.QueryRows("SELECT Brush_Data FROM dbo.KQ_BrushCardHistory WHERE Person_ID=@pid AND Brush_Date=@d", p).Select(r => Att.Trim(r["Brush_Data"])).FirstOrDefault() ?? "";
                var download = db.QueryRows("SELECT Brush_Time, Moc_No, Data_Flag FROM dbo.KQ_DownloadHistory WHERE Person_ID=@pid AND Brush_Date=@d ORDER BY Brush_Time", p)
                    .Select(r => new { brushTime = Att.Trim(r["Brush_Time"]), mocNo = Att.Trim(r["Moc_No"]), dataFlag = Att.NInt(r["Data_Flag"]), flagText = KqCommon.FlagLabel(r["Data_Flag"]) }).ToList();
                return AttResult.Success(new { personId, date = Att.DateText(dt), daily, items = daily, brushData = brushCard, download, readOnly = true });
            }
        }

        /* ==================== 导出数据装配（CSV 全列） ==================== */

        public static List<string[]> ExportDailyRows(SqlSession db, AttAccountCtx ctx, string userNo, KqFilterRequest f, bool historyOnly, out List<string> headers)
        {
            headers = new List<string>
            {
                "ID_KEY","Person_ID","Worktime_Date","OfWeek","Class_No","Class_Data",
                "Sect1_InFact","Sect1_OutFact","Sect2_InFact","Sect2_OutFact","Sect3_InFact","Sect3_OutFact",
                "Sect4_InFact","Sect4_OutFact","Sect5_InFact","Sect5_OutFact",
                "Must_Work","Fact_Work","Absent_Work","Reason","Leave_Hour","Leave_Data","Leave_Name",
                "Overtime_Hour","Overtime_Class","Late_Minute","Late_Data","Early_Minute","Early_Data","Brush_Data"
            };
            var suffix = KqCommon.Suffix(ctx);
            var deptFilter = KqCommon.ResolveDeptFilter(db, userNo, f.DeptId, f.DeptIds, out var allowed, out var unrestricted, out _);
            var p = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["@bgn"] = f.DateBgn, ["@end"] = f.DateEnd };
            var where = " d.Worktime_Date BETWEEN @bgn AND @end " + KqCommon.DeptPredicate(deptFilter, unrestricted, "p.Dept_ID", false);
            AddPersonFilter(f, "d.Person_ID", "ISNULL(p.Person_No,'')", "ISNULL(p.Person_Name,'')", "ISNULL(p.Card_No,'')", ref where, p);
            where += DailyExtraFilter(f, false);
            var rows = db.QueryRows("SELECT " + DailySelectCols + DailyFrom(suffix) + " WHERE " + where + " ORDER BY d.Worktime_Date, d.Person_ID, d.ID_KEY", p);
            var result = new List<string[]>();
            foreach (var r in rows)
            {
                result.Add(new[]
                {
                    Att.Str(r["ID_KEY"]), Att.Str(r["Person_ID"]), Att.Trim(r["Worktime_Date"]), Att.Trim(r["OfWeek"]), Att.Trim(r["Class_No"]), Att.Trim(r["Class_Data"]),
                    Att.Trim(r["Sect1_InFact"]), Att.Trim(r["Sect1_OutFact"]), Att.Trim(r["Sect2_InFact"]), Att.Trim(r["Sect2_OutFact"]), Att.Trim(r["Sect3_InFact"]), Att.Trim(r["Sect3_OutFact"]),
                    Att.Trim(r["Sect4_InFact"]), Att.Trim(r["Sect4_OutFact"]), Att.Trim(r["Sect5_InFact"]), Att.Trim(r["Sect5_OutFact"]),
                    KqCommon.FormatNum(KqCommon.Dbl(r["Must_Work"])), KqCommon.FormatNum(KqCommon.Dbl(r["Fact_Work"])), KqCommon.FormatNum(KqCommon.Dbl(r["Absent_Work"])),
                    Att.Trim(r["Reason"]), KqCommon.FormatNum(KqCommon.Dbl(r["Leave_Hour"])), Att.Trim(r["Leave_Data"]), Att.Trim(r["Leave_Name"]),
                    KqCommon.FormatNum(KqCommon.Dbl(r["Overtime_Hour"])), Att.Trim(r["Overtime_Class"]), KqCommon.FormatNum(KqCommon.Dbl(r["Late_Minute"])), Att.Trim(r["Late_Data"]),
                    KqCommon.FormatNum(KqCommon.Dbl(r["Early_Minute"])), Att.Trim(r["Early_Data"]), Att.Trim(r["Brush_Data"])
                });
            }
            return result;
        }

        public static List<string[]> ExportRawRows(SqlSession db, AttAccountCtx ctx, string userNo, KqFilterRequest f, out List<string> headers)
        {
            headers = new List<string> { "部门", "人员编号", "人员姓名", "卡号", "日期", "时刻", "机号", "设备名称", "Data_Flag", "数据类型", "来源文件名" };
            var where = RawWhere(db, userNo, ctx, f, out var p, out _);
            var rows = db.QueryRows("SELECT " + RawSelectCols + BuildRawFrom(KqCommon.Suffix(ctx)) + " WHERE " + where + " ORDER BY d.Brush_Date, d.Brush_Time, d.Person_ID, d.ID_KEY", p);
            return rows.Select(r => new[]
            {
                Att.Trim(r["Dept_Name"]), Att.Trim(r["Person_No"]), Att.Trim(r["Person_Name"]), Att.Trim(r["Card_No"]),
                Att.Trim(r["Brush_Date"]), Att.Trim(r["Brush_Time"]), Att.Trim(r["Moc_No"]), Att.Trim(r["MOC_Name"]),
                Att.Str(r["Data_Flag"]), KqCommon.FlagLabel(r["Data_Flag"]), Att.Trim(r["FileName"])
            }).ToList();
        }

        public static List<string[]> ExportInOutRows(SqlSession db, AttAccountCtx ctx, string userNo, KqFilterRequest f, out List<string> headers)
        {
            headers = new List<string> { "部门", "人员编号", "人员姓名", "卡号", "日期", "Data_In", "Data_Out", "外进次数", "外出次数", "异常提示" };
            var where = InOutWhere(db, userNo, ctx, f, out var p);
            var inCnt = TimesCountExpr("t.Data_In"); var outCnt = TimesCountExpr("t.Data_Out");
            var cols = " t.Person_ID, p.Person_No, p.Person_Name, dp.Dept_Name, t.Card_No, t.Brush_Date, t.Data_In, t.Data_Out, (" + inCnt + ") AS InCount, (" + outCnt + ") AS OutCount ";
            var rows = db.QueryRows("SELECT " + cols + BuildInOutFrom(KqCommon.Suffix(ctx)) + " WHERE " + where + " ORDER BY t.Brush_Date, t.Person_ID, t.ID_KEY", p);
            return rows.Select(r =>
            {
                var ic = Att.Int(r["InCount"]); var oc = Att.Int(r["OutCount"]);
                var hint = ic == 0 || oc == 0 ? "配对不完整" : (ic != oc ? "进出次数不等" : "");
                return new[] { Att.Trim(r["Dept_Name"]), Att.Trim(r["Person_No"]), Att.Trim(r["Person_Name"]), Att.Trim(r["Card_No"]), Att.Trim(r["Brush_Date"]), Att.Trim(r["Data_In"]), Att.Trim(r["Data_Out"]), ic.ToString(CultureInfo.InvariantCulture), oc.ToString(CultureInfo.InvariantCulture), hint };
            }).ToList();
        }
    }
}
