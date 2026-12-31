using PsnMgr.Bs;
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>
    /// 考勤月报表：查询（活动/History）、生成月报（1:1 复刻 CS uMonthRep.pas 口径）、
    /// 修正（白名单 + KQ_ModifyMonthly 暂存回写 + BS_KqMonthlyEditLog 留痕）与修正日志查询。
    /// </summary>
    public static class KqReportMonthly
    {
        public const string AccountLockRes = "KQ.Monthly.AccountLock";

        /* ==================== 查询 ==================== */

        public static List<KqMonthlySchema.ColDef> ColumnMeta(SqlSession db)
        {
            var customs = KqMonthlySchema.CustomNames(db);
            var leaves = KqMonthlySchema.LeaveKindNames(db);
            var list = new List<KqMonthlySchema.ColDef>();
            foreach (var c in KqMonthlySchema.All())
            {
                var copy = new KqMonthlySchema.ColDef { Db = c.Db, Key = c.Key, Kind = c.Kind, Editable = c.Editable, Group = c.Group, Title = c.Title };
                if (c.Group == "自定义")
                {
                    var idx = Array.IndexOf(KqMonthlySchema.CustomLetters, c.Db);
                    copy.Title = idx >= 0 ? customs[idx] : c.Title;
                }
                else if (c.Group == "请假明细" && c.Db.StartsWith("J"))
                {
                    var kind = c.Db.Split('_')[0];
                    if (leaves.TryGetValue(kind, out var kn)) copy.Title = kn + (c.Db.EndsWith("_Hour") ? "(时)" : "(天)");
                }
                list.Add(copy);
            }
            return list;
        }

        public static int MonthStartDay(SqlSession db)
        {
            var raw = db.Scalar("SELECT TOP 1 Param_Value FROM dbo.KQ_SysParam WHERE Param_Code='MonthStartDay' ORDER BY Param_ID DESC") as string;
            int start;
            if (!int.TryParse((raw ?? "").Trim(), out start) || start < 1 || start > 28) start = 1;
            return start;
        }

        /// <summary>
        /// 账期标签按结束月命名：起始日=1 为自然月；起始日=25 表示「上月25日 ~ 本月24日」。
        /// 计算后再与账套 [Date_Bgn, Date_End] 求交集，确保不越界。
        /// </summary>
        public static bool ResolvePeriodRange(SqlSession db, AttAccountCtx ctx, string month, out DateTime bgn, out DateTime end, out string errMsg)
        {
            bgn = end = DateTime.MinValue; errMsg = null;
            DateTime accBgn, accEnd;
            if (!Att.IsDate(ctx.DateBgn, out accBgn)) { errMsg = "账套开始日期无效"; return false; }
            if (!Att.IsDate(ctx.DateEnd ?? "", out accEnd)) accEnd = DateTime.Today;

            var m = (month ?? "").Trim();
            if (m.Length != 7 || !DateTime.TryParseExact(m + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ms))
            { errMsg = "月份格式须为 yyyy-MM"; return false; }
            var start = MonthStartDay(db);
            if (start == 1) { bgn = ms; end = ms.AddMonths(1).AddDays(-1); }
            else
            {
                end = ms.AddDays(start - 2);
                bgn = end.AddMonths(-1).AddDays(1);
            }
            if (end < accBgn || bgn > accEnd)
            { errMsg = "账期 " + m + "（" + Att.DateText(bgn) + " ~ " + Att.DateText(end) + "）不在当前账套区间（" + ctx.DateBgn + " ~ " + (ctx.DateEnd ?? "未指定") + "）内"; return false; }
            if (bgn < accBgn) bgn = accBgn;
            if (end > accEnd) end = accEnd;
            return true;
        }

        public static bool ResolveRangeForMonth(SqlSession db, AttAccountCtx ctx, string month, string dateBgn, string dateEnd, out DateTime bgn, out DateTime end, out string errMsg)
        {
            bgn = end = DateTime.MinValue; errMsg = null;
            if (!string.IsNullOrWhiteSpace(month))
                return ResolvePeriodRange(db, ctx, month, out bgn, out end, out errMsg);
            DateTime accBgn, accEnd;
            if (!Att.IsDate(ctx.DateBgn, out accBgn)) { errMsg = "账套开始日期无效"; return false; }
            if (!Att.IsDate(ctx.DateEnd ?? "", out accEnd)) accEnd = DateTime.Today;

            if (!string.IsNullOrWhiteSpace(dateBgn) || !string.IsNullOrWhiteSpace(dateEnd))
            {
                string msg;
                if (!KqCommon.CheckDateRange(dateBgn ?? "", dateEnd ?? "", 0, out bgn, out end, out msg)) { errMsg = msg; return false; }
                if (bgn < accBgn || end > accEnd) { errMsg = "查询区间须在账套区间 " + ctx.DateBgn + " ~ " + (ctx.DateEnd ?? "未指定") + " 内"; return false; }
                return true;
            }
            bgn = accBgn; end = accEnd;
            if (end < bgn) { errMsg = "账套区间无效"; return false; }
            return true;
        }

        private static string BuildMonthQueryBase(string userNo, AttAccountCtx ctx, SqlSession db, KqFilterRequest f, out Dictionary<string, object> p)
        {
            p = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var deptFilter = KqCommon.ResolveDeptFilter(db, userNo, f.DeptId, f.DeptIds, out var allowed, out var unrestricted, out _);
            var whereP = " ISNULL(p.Is_Del,0)=0 " + KqCommon.DeptPredicate(deptFilter, unrestricted, "p.Dept_ID", false);
            if (f.PersonId.HasValue && f.PersonId.Value > 0) { whereP += " AND p.Person_ID=@pid"; p["@pid"] = f.PersonId.Value; }
            if (f.PersonIds != null && f.PersonIds.Count > 0) whereP += " AND p.Person_ID IN (" + string.Join(",", f.PersonIds.Where(x => x > 0).Distinct().Take(10000)) + ")";
            if (!string.IsNullOrWhiteSpace(f.Keyword)) { whereP += " AND (p.Person_No LIKE @kw OR p.Person_Name LIKE @kw)"; p["@kw"] = "%" + f.Keyword.Trim() + "%"; }
            if (!string.IsNullOrWhiteSpace(f.ClassNo)) { whereP += " AND ISNULL(kp.Class_No,'')=@cls"; p["@cls"] = f.ClassNo.Trim(); }
            if (f.IncludeDisabled.HasValue && !f.IncludeDisabled.Value) whereP += " AND ISNULL(kp.Person_State,0)=0";

            var suffix = KqCommon.Suffix(ctx);
            var mTable = "dbo.KQ_Monthly" + suffix;
            string joinOn = " ON m.Person_ID=p.Person_ID";
            if (ctx.AccountFlag != 0) { joinOn += " AND m.Account_Code=@ac"; p["@ac"] = ctx.AccountCode; }

            var where = f.IncludeUnprocessed ? (" 1=1 ") : (" m.ID_KEY IS NOT NULL ");
            where += " AND (" + whereP + ")";
            var ex = (f.ExceptionType ?? "").Trim().ToLowerInvariant();
            switch (ex)
            {
                case "late": where += " AND ISNULL(m.TotalLate_Minute,0)>0"; break;
                case "early": where += " AND ISNULL(m.TotalEarly_Minute,0)>0"; break;
                case "absent": where += " AND ISNULL(m.AbsentWork_Hour,0)>0"; break;
                case "overtime": where += " AND ISNULL(m.Overtime_Hour,0)+ISNULL(m.Overrest_Hour,0)+ISNULL(m.Overholiday_Hour,0)>0"; break;
            }

            var mCols = string.Join(", ", KqMonthlySchema.All().Select(c => "m.[" + c.Db + "] AS [" + c.Db + "]"));
            var sql = @"SELECT p.Person_ID, ISNULL(p.Person_No,'') AS Person_No, ISNULL(p.Person_Name,'') AS Person_Name,
 ISNULL(p.Dept_ID,0) AS Dept_ID, ISNULL(dp.Dept_Name,'') AS Dept_Name, ISNULL(p.Card_No,'') AS Card_No,
 ISNULL(kp.Class_No,'') AS ClassNo, ISNULL(c.Class_Name,'') AS ClassName, ISNULL(kp.Person_State,0) AS PersonState,
 m.ID_KEY AS M_ID, CASE WHEN m.ID_KEY IS NULL THEN 0 ELSE 1 END AS M_Ok, m.Account_Code AS M_Account" + (mCols.Length > 0 ? "," + mCols : "") +
            " FROM dbo.ST_Person p LEFT JOIN dbo.KQ_Person kp ON kp.Person_ID=p.Person_ID LEFT JOIN dbo.ST_Department dp ON dp.Dept_ID=p.Dept_ID LEFT JOIN dbo.KQ_Class c ON c.Class_No=kp.Class_No LEFT JOIN " + mTable + " m" + joinOn +
            " WHERE " + where;
            return sql;
        }

        private static Dictionary<string, object> MapMonthlyItem(Dictionary<string, object> r, string ctxAccount)
        {
            var d = new Dictionary<string, object>
            {
                ["personId"] = Att.Int(r["Person_ID"]),
                ["personNo"] = Att.Trim(r["Person_No"]),
                ["personName"] = Att.Trim(r["Person_Name"]),
                ["deptId"] = Att.Int(r["Dept_ID"]),
                ["deptName"] = Att.Trim(r["Dept_Name"]),
                ["cardNo"] = Att.Trim(r["Card_No"]),
                ["classNo"] = Att.Trim(r["ClassNo"]),
                ["className"] = Att.Trim(r["ClassName"]),
                ["processed"] = Att.Int(r["M_Ok"]) == 1,
                ["accountCode"] = Att.Int(r["M_Ok"]) == 1 ? Att.Trim(r["M_Account"]) : ctxAccount
            };
            foreach (var c in KqMonthlySchema.All())
            {
                if (Att.Int(r["M_Ok"]) != 1) d[c.Key] = null;
                else if (c.Kind == "float") d[c.Key] = Math.Round(KqCommon.Dbl(r[c.Db]), 4);
                else d[c.Key] = (int)Math.Round(KqCommon.Dbl(r[c.Db]));
            }
            return d;
        }

        public static AttResult List(string accountHeader, string userNo, KqFilterRequest f, int page, int pageSize)
        {
            page = page <= 0 ? 1 : page; pageSize = pageSize <= 0 ? 50 : (pageSize > 500 ? 500 : pageSize);
            f = f ?? new KqFilterRequest();
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx, "40930", "40932"); if (err != null) return err;
                if (!ResolveRangeForMonth(db, ctx, f.Month, f.DateBgn, f.DateEnd, out var bgn, out var end, out var msg))
                    return KqCommon.Err(400, "40980", msg);

                var baseSql = BuildMonthQueryBase(userNo, ctx, db, f, out var p);
                var sumCols = string.Join(", ", KqMonthlySchema.All().Select(c => "SUM(CASE WHEN M_Ok=1 THEN ISNULL([" + c.Db + "],0) ELSE 0 END) AS [" + c.Db + "]"));
                var aggSql = "SELECT COUNT(1) AS totalRows, SUM(M_Ok) AS processedRows, COUNT(DISTINCT CASE WHEN M_Ok=1 THEN Person_ID END) AS persons, " + sumCols + " FROM (" + baseSql + ") b";
                var agg = db.QueryRows(aggSql, p).FirstOrDefault() ?? new Dictionary<string, object>();
                var total = Att.Int(agg["totalRows"]);

                p["@r0"] = (page - 1) * pageSize + 1; p["@r1"] = page * pageSize;
                var pageSql = "SELECT * FROM (SELECT ROW_NUMBER() OVER (ORDER BY b.Person_No, b.Person_ID) AS _rn, b.* FROM (" + baseSql + ") b) x WHERE _rn BETWEEN @r0 AND @r1 ORDER BY _rn";
                var items = db.QueryRows(pageSql, p).Select(r => MapMonthlyItem(r, ctx.AccountCode)).ToList();

                var summary = new Dictionary<string, object>();
                foreach (var c in KqMonthlySchema.All()) summary[c.Key] = c.Kind == "float" ? Math.Round(KqCommon.Dbl(agg[c.Db]), 2) : Att.Int(agg[c.Db]);
                var persons = Att.Int(agg["persons"]);
                var processedRows = Att.Int(agg["processedRows"]);
                summary["persons"] = persons;
                summary["processedRows"] = processedRows;
                summary["unprocessedRows"] = total - processedRows;
                summary["avgFactWork"] = persons > 0 ? Math.Round(KqCommon.Dbl(agg["FactWork_Days"]) / persons, 2) : 0;
                summary["avgFactWorkHour"] = persons > 0 ? Math.Round(KqCommon.Dbl(agg["FactWork_Hour"]) / persons, 2) : 0;
                var jSum = 0.0;
                for (var j = 101; j <= 118; j++) jSum += KqCommon.Dbl(agg["J" + j + "_Hour"]);
                var leaveDiff = KqCommon.Dbl(agg["TotalLeave_Hour"]) - jSum;
                summary["leaveHourDiff"] = Math.Round(leaveDiff, 4);
                summary["leaveCheckOk"] = Math.Abs(leaveDiff) < 0.01;

                return AttResult.Success(new { items, total, page, pageSize, summary, meta = BuildMeta(db, ctx, bgn, end, f.Month, f.IncludeUnprocessed) });
            }
        }

        private static object BuildMeta(SqlSession db, AttAccountCtx ctx, DateTime bgn, DateTime end, string month, bool includeUnprocessed)
        {
            var lastMonthly = KqCommon.Param(db, "LastMonthlyDate", "");
            var customs = KqMonthlySchema.CustomNames(db);
            var colMeta = ColumnMeta(db).Select(c => new { key = c.Key, dbColumn = c.Db, title = c.Title, group = c.Group, kind = c.Kind, editable = c.Editable }).ToList();
            var kinds = KqMonthlySchema.LeaveKindNames(db);
            var leaveList = new List<object>();
            for (var j = 101; j <= 118; j++)
                leaveList.Add(new { kindNo = "J" + j, kindName = kinds["J" + j], hourKey = "j" + j + "Hour", daysKey = "j" + j + "Days" });

            var rangeEndText = Att.DateText(end);
            var startDay = MonthStartDay(db);
            var periodHint = startDay == 1
                ? ""
                : "账期按每月 " + startDay + " 日起算（上月 " + startDay + " 日 ~ 本月 " + (startDay - 1) + " 日），标签按结束月命名";
            string warn = null;
            if (string.IsNullOrWhiteSpace(lastMonthly)) warn = "尚未生成月报（LastMonthlyDate 为空）";
            else if (string.CompareOrdinal(lastMonthly, rangeEndText) < 0) warn = "月报未生成/不完整（LastMonthlyDate=" + lastMonthly + " 早于当前区间末 " + rangeEndText + "）";

            return new
            {
                accountCode = ctx.AccountCode,
                accountName = ctx.AccountName,
                accountFlag = ctx.AccountFlag,
                source = ctx.AccountFlag == 0 ? "active" : "history",
                readOnly = ctx.AccountFlag != 0,
                tableName = "KQ_Monthly" + KqCommon.Suffix(ctx),
                month = month ?? "",
                monthStartDay = startDay,
                periodHint = periodHint,
                queryDateBgn = Att.DateText(bgn),
                queryDateEnd = rangeEndText,
                lastMonthlyDate = lastMonthly,
                warning = warn,
                customNames = customs,
                columns = colMeta,
                leaveKinds = leaveList,
                includeUnprocessed,
                schemaVersion = KqCommon.KqReportSchemaVersion,
                dataTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };
        }

        public static AttResult Detail(string accountHeader, string userNo, int personId)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx, "40930", "40932"); if (err != null) return err;
                if (personId <= 0) return KqCommon.Err(400, "40980", "personId 无效");
                var p = new Dictionary<string, object> { ["@pid"] = personId, ["@ac"] = ctx.AccountCode };
                var f = new KqFilterRequest { PersonId = personId, IncludeUnprocessed = true };
                var baseSql = BuildMonthQueryBase(userNo, ctx, db, f, out p);
                var r = db.QueryRows(baseSql, p).FirstOrDefault();
                var item = r != null ? MapMonthlyItem(r, ctx.AccountCode) : null;
                var kinds = KqMonthlySchema.LeaveKindNames(db);
                var customs = KqMonthlySchema.CustomNames(db);
                var leaveDetails = new List<object>();
                for (var j = 101; j <= 118; j++)
                {
                    var hk = "j" + j + "Hour"; var dk = "j" + j + "Days";
                    leaveDetails.Add(new { kindNo = "J" + j, kindName = kinds["J" + j], hourKey = hk, daysKey = dk, hour = item != null ? item[hk] : null, days = item != null ? item[dk] : null });
                }
                var customDetails = new List<object>();
                for (var i = 0; i < 12; i++)
                {
                    var k = KqMonthlySchema.CustomLetters[i].ToLowerInvariant();
                    customDetails.Add(new { key = KqMonthlySchema.CustomLetters[i], keyLower = k, name = customs[i], value = item != null ? item[k] : null });
                }
                var logs = LoadEditLogs(db, ctx.AccountCode, personId, null, 1, 50, out _);
                return AttResult.Success(new
                {
                    personId,
                    processed = item != null && (bool)item["processed"],
                    item,
                    data = item,
                    leaveDetails,
                    customDetails,
                    adjustLogs = logs,
                    lastMonthlyDate = KqCommon.Param(db, "LastMonthlyDate", ""),
                    meta = BuildMeta(db, ctx, DateTime.ParseExact(ctx.DateBgn, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                        string.IsNullOrWhiteSpace(ctx.DateEnd) ? DateTime.Today : DateTime.ParseExact(ctx.DateEnd, "yyyy-MM-dd", CultureInfo.InvariantCulture), null, true)
                });
            }
        }

        private static List<object> LoadEditLogs(SqlSession db, string accountCode, int? personId, int? action, int page, int pageSize, out int total)
        {
            var p = new Dictionary<string, object>();
            var where = " 1=1 ";
            if (!string.IsNullOrWhiteSpace(accountCode)) { where += " AND l.Account_Code=@ac"; p["@ac"] = accountCode; }
            if (personId.HasValue && personId.Value > 0) { where += " AND l.Person_ID=@pid"; p["@pid"] = personId.Value; }
            if (action.HasValue && action.Value > 0) { where += " AND l.Action=@act"; p["@act"] = action.Value; }
            total = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqMonthlyEditLog l WHERE " + where, p);
            p["@r0"] = (page - 1) * pageSize + 1; p["@r1"] = page * pageSize;
            return db.QueryRows(@"SELECT * FROM (SELECT ROW_NUMBER() OVER (ORDER BY l.ID_KEY DESC) AS _rn,
 l.ID_KEY, l.Person_ID, l.Account_Code, l.Action, l.Column_Name, l.Old_Value, l.New_Value, l.Batch_ID, l.Operator, l.Op_Time, l.Remark,
 ISNULL(sp.Person_No,'') AS Person_No, ISNULL(sp.Person_Name,'') AS Person_Name
 FROM dbo.BS_KqMonthlyEditLog l LEFT JOIN dbo.ST_Person sp ON sp.Person_ID=l.Person_ID WHERE " + where + ") x WHERE _rn BETWEEN @r0 AND @r1 ORDER BY _rn", p)
                .Select(r => (object)new
                {
                    idKey = Convert.ToInt64(r["ID_KEY"]),
                    personId = Att.Int(r["Person_ID"]),
                    personNo = Att.Trim(r["Person_No"]),
                    personName = Att.Trim(r["Person_Name"]),
                    accountCode = Att.Trim(r["Account_Code"]),
                    action = Att.Int(r["Action"]),
                    actionText = Att.Int(r["Action"]) == 1 ? "修正" : (Att.Int(r["Action"]) == 2 ? "删除修正" : "生成月报覆盖"),
                    columnName = Att.Trim(r["Column_Name"]),
                    oldValue = r["Old_Value"] == DBNull.Value || r["Old_Value"] == null ? (double?)null : KqCommon.Dbl(r["Old_Value"]),
                    newValue = r["New_Value"] == DBNull.Value || r["New_Value"] == null ? (double?)null : KqCommon.Dbl(r["New_Value"]),
                    batchId = r["Batch_ID"] == DBNull.Value || r["Batch_ID"] == null ? (long?)null : Convert.ToInt64(r["Batch_ID"]),
                    @operator = Att.Trim(r["Operator"]),
                    opTime = KqDataQuery.FormatDt(r["Op_Time"]),
                    remark = Att.Trim(r["Remark"])
                }).ToList();
        }

        public static AttResult AdjustLogs(string accountHeader, string userNo, int? personId, int? action, string dateBgn, string dateEnd, int page, int pageSize)
        {
            page = page <= 0 ? 1 : page; pageSize = pageSize <= 0 ? 50 : (pageSize > 500 ? 500 : pageSize);
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx, "40930", "40932"); if (err != null) return err;
                var p = new Dictionary<string, object>();
                var where = " 1=1 ";
                if (personId.HasValue && personId.Value > 0) { where += " AND l.Person_ID=@pid"; p["@pid"] = personId.Value; }
                if (action.HasValue && action.Value > 0) { where += " AND l.Action=@act"; p["@act"] = action.Value; }
                // 修正记录按当前账套查看（也可传 accountCode 参数覆盖）
                where += " AND l.Account_Code=@ac"; p["@ac"] = ctx.AccountCode;
                if (Att.IsDate(dateBgn ?? "", out var d1)) { where += " AND l.Op_Time>=@d1"; p["@d1"] = d1; }
                if (Att.IsDate(dateEnd ?? "", out var d2)) { where += " AND l.Op_Time<DATEADD(day,1,@d2)"; p["@d2"] = d2; }
                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqMonthlyEditLog l WHERE " + where, p);
                p["@r0"] = (page - 1) * pageSize + 1; p["@r1"] = page * pageSize;
                var items = db.QueryRows(@"SELECT * FROM (SELECT ROW_NUMBER() OVER (ORDER BY l.ID_KEY DESC) AS _rn,
 l.ID_KEY, l.Person_ID, l.Account_Code, l.Action, l.Column_Name, l.Old_Value, l.New_Value, l.Batch_ID, l.Operator, l.Op_Time, l.Remark,
 ISNULL(sp.Person_No,'') AS Person_No, ISNULL(sp.Person_Name,'') AS Person_Name
 FROM dbo.BS_KqMonthlyEditLog l LEFT JOIN dbo.ST_Person sp ON sp.Person_ID=l.Person_ID WHERE " + where + ") x WHERE _rn BETWEEN @r0 AND @r1 ORDER BY _rn", p)
                    .Select(r => new
                    {
                        idKey = Convert.ToInt64(r["ID_KEY"]), personId = Att.Int(r["Person_ID"]), personNo = Att.Trim(r["Person_No"]), personName = Att.Trim(r["Person_Name"]),
                        accountCode = Att.Trim(r["Account_Code"]), action = Att.Int(r["Action"]),
                        actionText = Att.Int(r["Action"]) == 1 ? "修正" : (Att.Int(r["Action"]) == 2 ? "删除修正" : "生成月报覆盖"),
                        columnName = Att.Trim(r["Column_Name"]),
                        oldValue = r["Old_Value"] == DBNull.Value || r["Old_Value"] == null ? (double?)null : KqCommon.Dbl(r["Old_Value"]),
                        newValue = r["New_Value"] == DBNull.Value || r["New_Value"] == null ? (double?)null : KqCommon.Dbl(r["New_Value"]),
                        batchId = r["Batch_ID"] == DBNull.Value || r["Batch_ID"] == null ? (long?)null : Convert.ToInt64(r["Batch_ID"]),
                        @operator = Att.Trim(r["Operator"]), opTime = KqDataQuery.FormatDt(r["Op_Time"]), remark = Att.Trim(r["Remark"])
                    }).ToList();
                return AttResult.Success(new { items, total, page, pageSize });
            }
        }

        /* ==================== 月报修正 ==================== */

        public static AttResult Adjust(string accountHeader, string userNo, KqMonthlyAdjustRequest req)
        {
            if (req == null || req.PersonId <= 0) return KqCommon.Err(400, "40985", "personId 必填且有效");
            using (var db = KqCommon.OpenDb())
            {
                // 历史账套修正固定 40986（表 8-2 / T09）
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx, "40930", "40986"); if (err != null) return err;
                var action = (req.Action ?? "adjust").Trim().ToLowerInvariant();
                if (action != "adjust" && action != "delete") return KqCommon.Err(400, "40985", "action 仅支持 adjust 或 delete");

                var input = req.Changes ?? req.Values ?? new Dictionary<string, object>();
                var allByLower = new Dictionary<string, KqMonthlySchema.ColDef>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in KqMonthlySchema.All()) { allByLower[c.Db] = c; allByLower[c.Key] = c; }
                var cleanChanges = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                var rejected = new List<string>();

                if (action == "adjust")
                {
                    foreach (var kv in input)
                    {
                        KqMonthlySchema.ColDef def;
                        if (string.IsNullOrWhiteSpace(kv.Key) || !allByLower.TryGetValue(kv.Key.Trim(), out def))
                        { rejected.Add(kv.Key); continue; }
                        if (!def.Editable) { rejected.Add(kv.Key); continue; }
                        var rawVal = UnwrapJson(kv.Value);
                        if (rawVal == null || !double.TryParse(Convert.ToString(rawVal, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out var dv))
                        { rejected.Add(kv.Key); continue; }
                        try { cleanChanges[def.Db] = KqMonthlySchema.ClampValue(def.Db, dv, true); }
                        catch (Exception ex) { return KqCommon.Err(400, "40985", "字段 " + def.Db + " 数值非法：" + ex.Message); }
                    }
                    if (rejected.Count > 0)
                        return KqCommon.Err(400, "40985", "存在不允许修正的字段：" + string.Join(",", rejected) + "（J101–J118、TotalLeave、主键、人员、账套及合计列只读）", new { rejectedFields = rejected });
                }

                db.Begin();
                try
                {
                    var lockVal = db.Scalar("DECLARE @r int; EXEC @r=sp_getapplock @Resource=@res, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=0; SELECT @r;",
                        SqlSession.P("@res", AccountLockRes));
                    if (lockVal == null || Att.Int(lockVal, -999) < 0)
                    {
                        db.Rollback();
                        return KqCommon.Err(409, "40987", "同一人/同一账套正在被他人修正，或年表汇总进行中，请稍后重试");
                    }

                    var mTable = "dbo.KQ_Monthly";
                    var p = new Dictionary<string, object> { ["@pid"] = req.PersonId, ["@ac"] = ctx.AccountCode };
                    var mRows = db.QueryRows("SELECT * FROM " + mTable + " WITH (UPDLOCK, HOLDLOCK) WHERE Person_ID=@pid AND Account_Code=@ac", p);
                    if (mRows.Count == 0)
                    {
                        db.Rollback();
                        return KqCommon.Err(409, "40981", "该人员当前账套月报尚未生成，不能修正（请先生成月报）");
                    }
                    var oldRow = mRows[0];

                    if (action == "delete")
                    {
                        if (!req.Confirm) { db.Rollback(); return KqCommon.Err(400, "40003", "删除修正会同时删除 KQ_Monthly 与 KQ_ModifyMonthly 记录，请勾选确认（confirm=true）"); }
                        var oldFact = oldRow["FactWork_Hour"] == DBNull.Value ? (double?)null : KqCommon.Dbl(oldRow["FactWork_Hour"]);
                        db.Exec("INSERT INTO dbo.BS_KqMonthlyEditLog(Person_ID, Account_Code, Action, Column_Name, Old_Value, New_Value, Batch_ID, Operator, Op_Time, Remark) VALUES (@pid,@ac,2,'*',@ov,NULL,NULL,@op,GETDATE(),@rm)",
                            new Dictionary<string, object> { ["@pid"] = req.PersonId, ["@ac"] = ctx.AccountCode, ["@ov"] = (object)oldFact ?? DBNull.Value, ["@op"] = KqCommon.TrimTo(userNo, 20), ["@rm"] = KqCommon.TrimTo(string.IsNullOrWhiteSpace(req.Reason) ? "删除修正（含暂存表）" : req.Reason, 200) });
                        db.Exec("DELETE FROM dbo.KQ_Monthly WHERE Person_ID=@pid AND Account_Code=@ac", p);
                        db.Exec("DELETE FROM dbo.KQ_ModifyMonthly WHERE Person_ID=@pid AND Account_Code=@ac", p);
                        db.Commit();
                        Att.Audit(db, userNo, "report", "month-delete", "KQ_Monthly", req.PersonId.ToString(), KqCommon.Json(new { account = ctx.AccountCode, oldFact }), null, "删除月报与修正暂存记录");
                        return AttResult.Success(new { personId = req.PersonId, action = "delete", deleted = true, needYearTotal = true, lastMonthlyDateChanged = false }, "已删除该人员月报与修正暂存（LastMonthlyDate 未改变），年表需重新汇总");
                    }

                    // 同步原行到 KQ_ModifyMonthly（先删后插防重复）
                    var nonIdCols = new List<string> { "Person_ID" };
                    nonIdCols.AddRange(KqMonthlySchema.All().Select(c => c.Db));
                    nonIdCols.Add("Account_Code");
                    var colListSql = string.Join(",", nonIdCols);
                    db.Exec("DELETE FROM dbo.KQ_ModifyMonthly WHERE Person_ID=@pid AND Account_Code=@ac", p);
                    db.Exec("INSERT INTO dbo.KQ_ModifyMonthly(" + colListSql + ") SELECT " + colListSql + " FROM dbo.KQ_Monthly WHERE Person_ID=@pid AND Account_Code=@ac", p);

                    var finalVals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    foreach (var col in KqMonthlySchema.All()) finalVals[col.Db] = KqCommon.Dbl(oldRow[col.Db]);
                    foreach (var kv in cleanChanges) finalVals[kv.Key] = kv.Value;

                    // 若改了迟到/早退 1–3 段分钟或次数，自动重算 TotalLate / TotalEarly 合计
                    if (cleanChanges.Keys.Any(k => k.StartsWith("Late") || k.StartsWith("Early")))
                    {
                        var lm = 0.0; var lt = 0; var em = 0.0; var et = 0;
                        for (var i = 1; i <= 3; i++)
                        {
                            lm += finalVals["Late" + i + "_Minute"]; lt += (int)Math.Round(finalVals["Late" + i + "_Times"]);
                            em += finalVals["Early" + i + "_Minute"]; et += (int)Math.Round(finalVals["Early" + i + "_Times"]);
                        }
                        finalVals["TotalLate_Minute"] = lm; finalVals["TotalLate_Times"] = lt;
                        finalVals["TotalEarly_Minute"] = em; finalVals["TotalEarly_Times"] = et;
                    }

                    // 仅写真正变化的列
                    var changes = new List<object>();
                    foreach (var col in KqMonthlySchema.All())
                    {
                        var ov = KqCommon.Dbl(oldRow[col.Db]);
                        var nv = finalVals[col.Db];
                        if (Math.Abs(ov - nv) < 0.000001) continue;
                        changes.Add(new { columnName = col.Db, oldValue = Math.Round(ov, 4), newValue = Math.Round(nv, 4) });
                    }
                    if (changes.Count == 0)
                    {
                        db.Commit();
                        return AttResult.Success(new { personId = req.PersonId, action = "adjust", changedColumns = new string[0], changes = new object[0], needYearTotal = false, lastMonthlyDateChanged = false }, "数值未发生变化，未写入修正记录");
                    }

                    var changedCols = new List<string>();
                    foreach (var col in KqMonthlySchema.All())
                    {
                        var ov = KqCommon.Dbl(oldRow[col.Db]);
                        var nv = finalVals[col.Db];
                        if (Math.Abs(ov - nv) < 0.000001) continue;
                        changedCols.Add("[" + col.Db + "]=" + KqMonthlySchema.ValueLiteral(col.Db, nv));
                        InsertEditLog(db, req.PersonId, ctx.AccountCode, 1, col.Db, ov, nv, null, userNo, req.Reason);
                    }

                    // 更新暂存行 → 删除 KQ_Monthly → 从暂存 INSERT 回写
                    db.Exec("UPDATE dbo.KQ_ModifyMonthly SET " + string.Join(",", changedCols) + " WHERE Person_ID=@pid AND Account_Code=@ac", p);
                    db.Exec("DELETE FROM dbo.KQ_Monthly WHERE Person_ID=@pid AND Account_Code=@ac", p);
                    db.Exec("INSERT INTO dbo.KQ_Monthly(" + colListSql + ") SELECT " + colListSql + " FROM dbo.KQ_ModifyMonthly WHERE Person_ID=@pid AND Account_Code=@ac", p);

                    // 回填本批次 Batch_ID（取该人本次最小未设批次号的日志 ID_KEY）
                    var batchId = db.ScalarInt("SELECT MIN(ID_KEY) FROM dbo.BS_KqMonthlyEditLog WHERE Person_ID=@pid AND Account_Code=@ac AND Batch_ID IS NULL AND Action=1", p);
                    if (batchId > 0)
                        db.Exec("UPDATE dbo.BS_KqMonthlyEditLog SET Batch_ID=@bid WHERE Person_ID=@pid AND Account_Code=@ac AND Batch_ID IS NULL AND Action=1", new Dictionary<string, object> { ["@pid"] = req.PersonId, ["@ac"] = ctx.AccountCode, ["@bid"] = batchId });

                    db.Commit();
                    Att.Audit(db, userNo, "report", "month-adjust", "KQ_Monthly", req.PersonId.ToString(), KqCommon.Json(new { account = ctx.AccountCode, person = req.PersonId }), KqCommon.Json(new { changes, batchId }), "月报修正保存");
                    return AttResult.Success(new
                    {
                        personId = req.PersonId,
                        action = "adjust",
                        changedColumns = changes.Select(c => c.GetType().GetProperty("columnName").GetValue(c, null)).ToList(),
                        changes,
                        batchId,
                        needYearTotal = true,
                        lastMonthlyDateChanged = false
                    }, "月报修正已保存并留痕；LastMonthlyDate 未改变，年表需重新汇总");
                }
                catch (Exception ex)
                {
                    try { db.Rollback(); } catch { }
                    return KqCommon.Err(500, "40987", "月报修正事务已回滚：" + ex.Message);
                }
            }
        }

        private static object UnwrapJson(object value)
        {
            if (value is System.Text.Json.JsonElement el)
            {
                if (el.ValueKind == System.Text.Json.JsonValueKind.Number && el.TryGetDouble(out var d)) return d;
                if (el.ValueKind == System.Text.Json.JsonValueKind.String) return el.GetString();
                if (el.ValueKind == System.Text.Json.JsonValueKind.Null || el.ValueKind == System.Text.Json.JsonValueKind.Undefined) return null;
                return el.GetRawText();
            }
            return value;
        }

        private static void InsertEditLog(SqlSession db, int personId, string accountCode, int action, string columnName, double? oldV, double? newV, long? batchId, string userNo, string reason)
        {
            var p = new Dictionary<string, object>
            {
                ["@pid"] = personId, ["@ac"] = KqCommon.TrimTo(accountCode, 20), ["@a"] = action,
                ["@cn"] = KqCommon.TrimTo(columnName ?? "*", 40),
                ["@ov"] = oldV.HasValue ? (object)oldV.Value : DBNull.Value,
                ["@nv"] = newV.HasValue ? (object)newV.Value : DBNull.Value,
                ["@bid"] = batchId.HasValue ? (object)batchId.Value : DBNull.Value,
                ["@op"] = KqCommon.TrimTo(userNo, 20),
                ["@rm"] = KqCommon.TrimTo(reason, 200)
            };
            db.Exec("INSERT INTO dbo.BS_KqMonthlyEditLog(Person_ID, Account_Code, Action, Column_Name, Old_Value, New_Value, Batch_ID, Operator, Op_Time, Remark) VALUES (@pid,@ac,@a,@cn,@ov,@nv,@bid,@op,GETDATE(),@rm)", p);
        }

        /* ==================== 生成月报（CS uMonthRep 口径） ==================== */

        private class CalcParams
        {
            public int HourToDay;
            public int Decimals;
            public int OneDay, HalfDay, AbsentOneDay, AbsentHalfDay;
            public double OverTimeDay;
        }

        private static CalcParams LoadCalcParams(SqlSession db) => new CalcParams
        {
            HourToDay = KqCommon.ParamInt(db, "HourToDay", 1),
            Decimals = Math.Max(0, Math.Min(4, KqCommon.ParamInt(db, "Decimal", 2))),
            OneDay = KqCommon.ParamInt(db, "OneDay", 80),
            HalfDay = KqCommon.ParamInt(db, "HalfDay", 20),
            AbsentOneDay = KqCommon.ParamInt(db, "Absent_OneDay", 75),
            AbsentHalfDay = KqCommon.ParamInt(db, "Absent_HalfDay", 25),
            OverTimeDay = KqCommon.ParamDouble(db, "OverTimeDay", 8)
        };

        private static double FnFormatDay(double must, double fact, int flag, CalcParams cp)
        {
            if (must == 0 || fact == 0) return 0;
            if (cp.HourToDay == 0)
            {
                var rate = (int)Math.Round((fact * 100.0) / must, MidpointRounding.ToEven);
                if (flag != 2)
                    return rate >= cp.OneDay ? 1.0 : (rate >= cp.HalfDay ? 0.5 : 0.0);
                return rate >= cp.AbsentOneDay ? 1.0 : (rate >= cp.AbsentHalfDay ? 0.5 : 0.0);
            }
            return Math.Round(fact / must, cp.Decimals, MidpointRounding.ToEven);
        }

        private static List<int> ResolveCalcPersons(SqlSession db, string userNo, int? deptId, List<int> deptIds, List<int> personIds)
        {
            var deptFilter = KqCommon.ResolveDeptFilter(db, userNo, deptId, deptIds, out var allowed, out var unrestricted, out _);
            var sql = "SELECT p.Person_ID FROM dbo.ST_Person p INNER JOIN dbo.KQ_Person kp ON kp.Person_ID=p.Person_ID WHERE ISNULL(p.Is_Del,0)=0"
                + KqCommon.DeptPredicate(deptFilter, unrestricted, "p.Dept_ID", false);
            var candidates = new HashSet<int>(db.QueryRows(sql).Select(r => Att.Int(r["Person_ID"])).Where(x => x > 0));
            if (personIds != null && personIds.Count > 0)
                return personIds.Where(x => x > 0 && candidates.Contains(x)).Distinct().OrderBy(x => x).ToList();
            return candidates.OrderBy(x => x).ToList();
        }

        private static AttResult CheckMonthlyCalcGate(SqlSession db, string accountCode, out string runningJobId)
        {
            runningJobId = null;
            var r = db.QueryRows("SELECT TOP 1 Job_ID FROM dbo.BS_KqReportJob WHERE Job_Type='MonthlyCalc' AND Account_Code=@ac AND Status IN (0,1) ORDER BY Job_ID DESC", SqlSession.P("@ac", accountCode)).FirstOrDefault();
            if (r != null) { runningJobId = KqCommon.MakeJobId("rpt", Convert.ToInt64(r["Job_ID"])); return KqCommon.Err(409, "40984", "该账套已有生成月报作业正在排队或执行中", new { runningJobId }); }
            var y = db.QueryRows("SELECT TOP 1 Job_ID FROM dbo.BS_KqReportJob WHERE Job_Type='YearTotal' AND Status IN (0,1) ORDER BY Job_ID DESC").FirstOrDefault();
            if (y != null) { runningJobId = KqCommon.MakeJobId("rpt", Convert.ToInt64(y["Job_ID"])); return KqCommon.Err(409, "40988", "年表汇总正在进行中，暂不能生成月报", new { runningJobId }); }
            return null;
        }

        public static AttResult CalcPreview(string accountHeader, string userNo, KqMonthlyCalcRequest req)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx, "40930", "40986"); if (err != null) return err;
                req = req ?? new KqMonthlyCalcRequest();
                if (!ResolveRangeForMonth(db, ctx, req.Month, req.DateBgn, req.DateEnd, out var bgn, out var end, out var msg))
                    return KqCommon.Err(400, "40980", msg);
                var b = Att.DateText(bgn); var e = Att.DateText(end);
                var persons = ResolveCalcPersons(db, userNo, req.DeptId, req.DeptIds, req.PersonIds);
                int willDelete = 0, hasDailyPersons = 0;
                if (persons.Count > 0)
                {
                    db.Exec("IF OBJECT_ID('tempdb..#mcalc_p') IS NOT NULL DROP TABLE #mcalc_p");
                    db.Exec("CREATE TABLE #mcalc_p(Person_ID int PRIMARY KEY)");
                    for (var i = 0; i < persons.Count; i += 1000)
                        db.Exec("INSERT INTO #mcalc_p VALUES (" + string.Join("),(", persons.Skip(i).Take(1000)) + ")");
                    willDelete = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Monthly m INNER JOIN #mcalc_p t ON t.Person_ID=m.Person_ID WHERE m.Account_Code=@ac", SqlSession.P("@ac", ctx.AccountCode));
                    hasDailyPersons = db.ScalarInt("SELECT COUNT(DISTINCT d.Person_ID) FROM dbo.KQ_Daily d INNER JOIN #mcalc_p t ON t.Person_ID=d.Person_ID WHERE d.Worktime_Date BETWEEN @b AND @e", SqlSession.P("@b", b), SqlSession.P("@e", e));
                    db.Exec("DROP TABLE #mcalc_p");
                }
                var gate = CheckMonthlyCalcGate(db, ctx.AccountCode, out var runningJobId);
                var lastMonthly = KqCommon.Param(db, "LastMonthlyDate", "");
                return AttResult.Success(new
                {
                    month = req.Month ?? "",
                    dateBgn = b,
                    dateEnd = e,
                    personCount = persons.Count,
                    willDeleteRows = willDelete,
                    willWriteRows = hasDailyPersons,
                    hasDailyPersons,
                    lastMonthlyDateCurrent = lastMonthly,
                    lastMonthlyDateTarget = e,
                    lastMonthlyDateText = "将把 LastMonthlyDate 从 " + (string.IsNullOrWhiteSpace(lastMonthly) ? "(空)" : lastMonthly) + " 改为 " + e + "（影响账套结转门槛）",
                    canSubmit = gate == null && persons.Count > 0,
                    runningJobId,
                    warning = gate != null ? gate.Message : (persons.Count == 0 ? "所选范围内没有可处理人员" : "生成月报将按人先删后插覆盖 KQ_Monthly，并在全部成功后更新 LastMonthlyDate")
                });
            }
        }

        public static AttResult CreateCalc(string accountHeader, string userNo, KqMonthlyCalcRequest req)
        {
            if (req == null || !req.Confirm) return KqCommon.Err(400, "40003", "生成月报将覆盖所选账套的月报数据并更新 LastMonthlyDate，请二次确认（confirm=true）");
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx, "40930", "40986"); if (err != null) return err;
                if (!ResolveRangeForMonth(db, ctx, req.Month, req.DateBgn, req.DateEnd, out var bgn, out var end, out var msg))
                    return KqCommon.Err(400, "40980", msg);
                var persons = ResolveCalcPersons(db, userNo, req.DeptId, req.DeptIds, req.PersonIds);
                if (persons.Count == 0) return KqCommon.Err(400, "40980", "所选范围内没有可处理人员");

                long jobId = 0;
                db.Begin();
                try
                {
                    // 事务锁校验同账套无进行中生成作业，也无年表汇总进行中
                    var gate = CheckMonthlyCalcGateLocked(db, ctx.AccountCode, out var conflictCode);
                    if (gate != null) { db.Rollback(); return gate; }
                    var b = Att.DateText(bgn); var e = Att.DateText(end);
                    var pj = KqCommon.Json(new { dateBgn = b, dateEnd = e, month = req.Month ?? "", personIds = persons, batchSize = 50 });
                    jobId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqReportJob(Job_Type, Report_Key, Account_Code, Param_Json, Status, Progress, Total, Operator, Create_Time, Expire_Time)
OUTPUT INSERTED.Job_ID VALUES ('MonthlyCalc','KqMonthlyCalc',@ac,@pj,0,0,@tot,@op,GETDATE(),DATEADD(day,7,GETDATE()))",
                        SqlSession.P("@ac", ctx.AccountCode), SqlSession.P("@pj", pj), SqlSession.P("@tot", persons.Count), SqlSession.P("@op", KqCommon.TrimTo(userNo, 50))));
                    db.Commit();
                    Att.Audit(db, userNo, "report", "month-calc-create", "BS_KqReportJob", jobId.ToString(), null, pj, "创建生成月报作业");
                }
                catch
                {
                    try { db.Rollback(); } catch { }
                    throw;
                }
                return AttResult.Success(new { jobId = KqCommon.MakeJobId("rpt", jobId), status = 0, statusText = "排队中", personCount = persons.Count, dateBgn = Att.DateText(bgn), dateEnd = Att.DateText(end) }, "生成月报作业已创建，后台按人员分片执行");
            }
        }

        private static AttResult CheckMonthlyCalcGateLocked(SqlSession db, string accountCode, out string conflictCode)
        {
            // 查询 BS_KqReportJob 中带 UPDLOCK/HOLDLOCK，配合应用锁保证并发安全
            var l = db.Scalar("DECLARE @r int; EXEC @r=sp_getapplock @Resource='KQ.Monthly.AccountLock', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=0; SELECT @r;");
            if (l == null || Att.Int(l, -999) < 0) { conflictCode = "40984"; return KqCommon.Err(409, "40984", "同账套存在正在执行的月报修正，请稍后重试"); }
            var c = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqReportJob WITH (UPDLOCK, HOLDLOCK) WHERE Job_Type='MonthlyCalc' AND Account_Code=@ac AND Status IN (0,1)", SqlSession.P("@ac", accountCode));
            if (c > 0) { conflictCode = "40984"; return KqCommon.Err(409, "40984", "该账套已有生成月报作业正在排队或执行中"); }
            var y = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqReportJob WHERE Job_Type='YearTotal' AND Status IN (0,1)");
            if (y > 0) { conflictCode = "40988"; return KqCommon.Err(409, "40988", "年表汇总正在进行中，暂不能生成月报"); }
            conflictCode = null; return null;
        }

        public static bool ProcessOneMonthlyCalcJob()
        {
            long jobId = 0;
            using (var db = KqCommon.OpenDb())
            {
                // 回收进程崩溃留下的超 15 分钟心跳任务
                db.Exec("UPDATE dbo.BS_KqReportJob SET Status=4, Error_Msg='作业执行中断（心跳超时），请重新发起', Finish_Time=GETDATE() WHERE Job_Type='MonthlyCalc' AND Status=1 AND (Heartbeat_Time IS NULL OR Heartbeat_Time < DATEADD(minute,-15,GETDATE()))");
                db.Begin();
                try
                {
                    var r = db.QueryRows("SELECT TOP 1 Job_ID FROM dbo.BS_KqReportJob WITH (UPDLOCK, READPAST) WHERE Job_Type='MonthlyCalc' AND Status=0 ORDER BY Job_ID").FirstOrDefault();
                    if (r == null) { db.Rollback(); return false; }
                    jobId = Convert.ToInt64(r["Job_ID"]);
                    db.Exec("UPDATE dbo.BS_KqReportJob SET Status=1, Start_Time=GETDATE(), Heartbeat_Time=GETDATE() WHERE Job_ID=@id", SqlSession.P("@id", jobId));
                    db.Commit();
                }
                catch { db.Rollback(); throw; }
            }
            RunMonthlyCalcJob(jobId);
            return true;
        }

        private static void RunMonthlyCalcJob(long jobId)
        {
            string accountCode, bStr, eStr, userNo; int batchSize = 50;
            List<int> persons = new List<int>();
            using (var db = KqCommon.OpenDb())
            {
                var r = db.QueryRows("SELECT * FROM dbo.BS_KqReportJob WHERE Job_ID=@id", SqlSession.P("@id", jobId)).FirstOrDefault();
                if (r == null) return;
                accountCode = Att.Trim(r["Account_Code"]); userNo = Att.Trim(r["Operator"]);
                var pj = KqCommon.JsonParse<Dictionary<string, object>>(Att.Trim(r["Param_Json"]), new Dictionary<string, object>());
                bStr = pj != null && pj.ContainsKey("dateBgn") ? Att.Trim(pj["dateBgn"]) : "";
                eStr = pj != null && pj.ContainsKey("dateEnd") ? Att.Trim(pj["dateEnd"]) : "";
                if (pj != null && pj.TryGetValue("batchSize", out var bs)) int.TryParse(Att.Str(bs), out batchSize);
                if (batchSize < 5) batchSize = 50;
                if (pj != null && pj.TryGetValue("personIds", out var pl) && pl is System.Text.Json.JsonElement arr)
                    foreach (var x in arr.EnumerateArray()) if (x.TryGetInt32(out var v)) persons.Add(v);
            }

            if (persons.Count == 0 || string.IsNullOrWhiteSpace(bStr) || string.IsNullOrWhiteSpace(eStr))
            {
                using (var db = KqCommon.OpenDb())
                    db.Exec("UPDATE dbo.BS_KqReportJob SET Status=4, Error_Msg='月报作业参数无效', Finish_Time=GETDATE() WHERE Job_ID=@id", SqlSession.P("@id", jobId));
                return;
            }

            var failed = new List<object>();
            var failedTotal = 0;
            var insertedCount = 0; var deletedCount = 0; var doneCount = 0;
            var cancelled = false;

            using (var db = KqCommon.OpenDb())
            {
                var cp = LoadCalcParams(db);
                for (var off = 0; off < persons.Count; off += batchSize)
                {
                    var st = Att.Int(db.Scalar("SELECT Status FROM dbo.BS_KqReportJob WHERE Job_ID=@id", SqlSession.P("@id", jobId)), 1);
                    if (st == 5) { cancelled = true; break; }

                    var slice = persons.Skip(off).Take(batchSize).ToList();
                    var idList = string.Join(",", slice);
                    var dict = new Dictionary<string, object> { ["@b"] = bStr, ["@e"] = eStr, ["@ac"] = accountCode };

                    var dailyRows = db.QueryRows("SELECT d.*, ISNULL(c.Class_Mark,'') AS Class_Mark FROM dbo.KQ_Daily d LEFT JOIN dbo.KQ_Class c ON c.Class_No=d.Class_No WHERE d.Worktime_Date BETWEEN @b AND @e AND d.Person_ID IN (" + idList + ") ORDER BY d.Person_ID, d.Worktime_Date, d.ID_KEY", dict);
                    var grouped = dailyRows.GroupBy(x => Att.Int(x["Person_ID"])).ToDictionary(g => g.Key, g => g.ToList());
                    var restMap = db.QueryRows("SELECT Person_ID, ISNULL(Rest_Days,'') AS Rest_Days FROM dbo.KQ_Person WHERE Person_ID IN (" + idList + ")", dict)
                        .ToDictionary(r => Att.Int(r["Person_ID"]), r => Att.Trim(r["Rest_Days"]));
                    var oldMap = db.QueryRows("SELECT Person_ID, FactWork_Hour FROM dbo.KQ_Monthly WHERE Account_Code=@ac AND Person_ID IN (" + idList + ")", dict)
                        .GroupBy(r => Att.Int(r["Person_ID"])).ToDictionary(g => g.Key, g => KqCommon.Dbl(g.First()["FactWork_Hour"]));

                    foreach (var pid in slice)
                    {
                        try
                        {
                            List<Dictionary<string, object>> rows;
                            grouped.TryGetValue(pid, out rows);
                            var restDays = restMap.TryGetValue(pid, out var rd) ? rd : "";
                            var vals = CalcPersonValues(rows ?? new List<Dictionary<string, object>>(), restDays, cp);
                            var hasDaily = rows != null && rows.Count > 0;
                            var oldFact = oldMap.TryGetValue(pid, out var of) ? of : 0.0;
                            var hadOld = oldMap.ContainsKey(pid);

                            db.Begin();
                            try
                            {
                                var delN = db.Exec("DELETE FROM dbo.KQ_Monthly WHERE Person_ID=@pid AND Account_Code=@ac", SqlSession.P("@pid", pid), SqlSession.P("@ac", accountCode));
                                deletedCount += delN;
                                if (hasDaily)
                                {
                                    var cols = KqMonthlySchema.InsertColNames();
                                    var valParts = new List<string> { pid.ToString(CultureInfo.InvariantCulture) };
                                    foreach (var cd in KqMonthlySchema.All()) valParts.Add(KqMonthlySchema.ValueLiteral(cd.Db, vals[cd.Db]));
                                    valParts.Add("'" + accountCode.Replace("'", "''") + "'");
                                    db.Exec("INSERT INTO dbo.KQ_Monthly(" + string.Join(",", cols) + ") VALUES (" + string.Join(",", valParts) + ")");
                                    insertedCount++;
                                }
                                if (hasDaily || hadOld)
                                    InsertEditLog(db, pid, accountCode, 3, "FactWork_Hour", hadOld ? (double?)oldFact : null, hasDaily ? (double?)vals["FactWork_Hour"] : null, jobId, userNo, "生成月报覆盖");
                                db.Commit();
                            }
                            catch
                            {
                                db.Rollback();
                                throw;
                            }
                        }
                        catch (Exception ex)
                        {
                            failedTotal++;
                            if (failed.Count < 500) failed.Add(new { personId = pid, error = Att.Cut(ex.Message, 200) });
                        }
                        doneCount++;
                    }

                    var detailJson = KqCommon.Json(new { insertedCount, deletedCount, failedCount = failedTotal, failed });
                    db.Exec("UPDATE dbo.BS_KqReportJob SET Progress=@pg, Row_Count=@rc, Detail_Json=@dj, Heartbeat_Time=GETDATE() WHERE Job_ID=@id",
                        SqlSession.P("@pg", doneCount), SqlSession.P("@rc", insertedCount), SqlSession.P("@dj", detailJson), SqlSession.P("@id", jobId));
                }
                var finalStatus = cancelled ? 5 : (failedTotal == 0 ? 2 : (insertedCount > 0 ? 3 : 4));
                string msg = cancelled ? "月报生成已取消：已提交人员保留，LastMonthlyDate 未更新" : (finalStatus == 2 ? "月报生成完成" : "部分人员生成失败，LastMonthlyDate 未更新，请重跑补齐");

                if (!cancelled && failedTotal == 0)
                {
                    db.Begin();
                    try
                    {
                        db.Exec("UPDATE dbo.KQ_SysParam SET Param_Value=@e WHERE Param_Code='LastMonthlyDate'", SqlSession.P("@e", eStr));
                        db.Exec("UPDATE dbo.BS_KqReportJob SET Status=2, Progress=Total, Error_Msg=NULL, Detail_Json=@dj, Finish_Time=GETDATE(), Heartbeat_Time=GETDATE() WHERE Job_ID=@id",
                            SqlSession.P("@dj", KqCommon.Json(new { insertedCount, deletedCount, failedCount = 0, message = msg })), SqlSession.P("@id", jobId));
                        db.Commit();
                    }
                    catch { db.Rollback(); throw; }
                }
                else
                {
                    db.Exec("UPDATE dbo.BS_KqReportJob SET Status=@st, Error_Msg=@em, Detail_Json=@dj, Finish_Time=GETDATE(), Heartbeat_Time=GETDATE() WHERE Job_ID=@id",
                        SqlSession.P("@st", finalStatus), SqlSession.P("@em", KqCommon.TrimTo(msg, 500)),
                        SqlSession.P("@dj", KqCommon.Json(new { insertedCount, deletedCount, failedCount = failedTotal, failed, message = msg })), SqlSession.P("@id", jobId));
                }

                Att.Audit(db, userNo, "report", "month-calc-done", "KQ_Monthly", accountCode, null, KqCommon.Json(new { finalStatus, insertedCount, deletedCount, msg }), msg);
            }
        }

        private static Dictionary<string, double> CalcPersonValues(List<Dictionary<string, object>> rows, string restDays, CalcParams cp)
        {
            var v = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in KqMonthlySchema.All()) v[c.Db] = 0;
            var rest = restDays ?? string.Empty;
            var isHalfDay = rest.IndexOf(".5", StringComparison.Ordinal) > 0;

            foreach (var r in rows)
            {
                var liMustWork = KqCommon.Dbl(r["Must_Work"]);
                var liMustDay = 0.0;
                if (liMustWork > 0)
                {
                    if (isHalfDay)
                    {
                        DateTime wd;
                        if (Att.IsDate(Att.Trim(r["Worktime_Date"]), out wd))
                        {
                            var dow = wd.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)wd.DayOfWeek; // Delphi DayOfTheWeek 周一=1..周日=7
                            liMustDay = rest.IndexOf(dow.ToString(CultureInfo.InvariantCulture) + ".5", StringComparison.Ordinal) >= 0 ? 0.5 : 1.0;
                        }
                        else liMustDay = 1.0;
                    }
                    else liMustDay = 1.0;
                }
                v["MustWork_Hour"] += liMustWork; v["MustWork_Days"] += liMustDay;

                var factHour = KqCommon.Dbl(r["Fact_Work"]);
                var otHour = KqCommon.Dbl(r["Overtime_Hour"]);
                var otCls = Att.Trim(r["Overtime_Class"]);
                var isXTime = (otCls == "X" || otCls == "J") && otHour > 0;
                if (factHour > 0 || isXTime)
                {
                    var fDay = liMustDay * FnFormatDay(liMustWork, factHour, 0, cp);
                    v["FactWork_Hour"] += factHour; v["FactWork_Days"] += fDay;
                    if (int.TryParse(Att.Trim(r["Class_Mark"]), out var mark) && mark >= 1 && mark <= 12)
                        v[KqMonthlySchema.CustomLetters[mark - 1]] += 1;
                }

                var absHour = KqCommon.Dbl(r["Absent_Work"]);
                if (absHour > 0)
                {
                    v["AbsentWork_Hour"] += absHour;
                    v["AbsentWork_Days"] += liMustDay * FnFormatDay(liMustWork, absHour, 2, cp);
                }

                if (KqCommon.Dbl(r["Leave_Hour"]) > 0)
                {
                    var ld = Att.Trim(r["Leave_Data"]);
                    var tokens = (ld ?? "").Split(',');
                    foreach (var tk in tokens)
                    {
                        if (string.IsNullOrWhiteSpace(tk) || tk.Trim().Length < 5) continue;
                        var t = tk.Trim();
                        if (t.Length < 4 || !int.TryParse(t.Substring(1, Math.Min(3, t.Length - 1)), out var codeNum)) continue;
                        var idx = codeNum - 100; // 1..18 对应 J101..J118
                        if (idx < 1 || idx > 18) continue;
                        var hourSub = t.Length > 5 ? t.Substring(5, Math.Min(5, t.Length - 5)) : "";
                        if (!double.TryParse(hourSub.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var lh)) continue;
                        var lDay = FnFormatDay(liMustWork, lh, 0, cp);
                        if (liMustWork < KqCommon.Dbl(r["Leave_Hour"])) lDay = 1.0;
                        var colName = "J" + (100 + idx);
                        v[colName + "_Hour"] += lh; v[colName + "_Days"] += lDay;
                        v["TotalLeave_Hour"] += lh; v["TotalLeave_Days"] += lDay;
                    }
                }

                if (otHour > 0)
                {
                    var od = FnFormatDay(cp.OverTimeDay, otHour, 0, cp);
                    var c0 = otCls.Length == 0 ? "P" : otCls.Substring(0, 1);
                    var prefix = c0 == "X" ? "Overrest" : (c0 == "J" ? "Overholiday" : "Overtime");
                    v[prefix + "_Hour"] += otHour; v[prefix + "_Days"] += od;
                }

                var lateMin = (int)Math.Round(KqCommon.Dbl(r["Late_Minute"]));
                if (lateMin > 0) AccLateEarly(Att.Trim(r["Late_Data"]), "Late", v);

                var earlyMin = (int)Math.Round(KqCommon.Dbl(r["Early_Minute"]));
                if (earlyMin > 0) AccLateEarly(Att.Trim(r["Early_Data"]), "Early", v);
            }

            // tinyint 列在写入前保持整数语义
            foreach (var cd in KqMonthlySchema.All().Where(c => c.Kind == "times")) v[cd.Db] = Math.Max(0, Math.Min(255, Math.Round(v[cd.Db])));
            return v;
        }

        private static void AccLateEarly(string data, string prefix, Dictionary<string, double> v)
        {
            if (string.IsNullOrEmpty(data)) return;
            foreach (var rawTk in data.Split(','))
            {
                var tk = (rawTk ?? "").Trim();
                if (tk.Length < 3 || tk[0] < '1' || tk[0] > '3') continue;
                var slash = tk.IndexOf('/');
                var minIdx = 1; var valStart = 2;
                if (slash >= 1) { minIdx = 0; valStart = slash + 1; }
                else if (tk.Length < 3) continue;
                if (!int.TryParse(tk.Substring(minIdx, 1), out var seg) || seg < 1 || seg > 3) continue;
                var valStr = tk.Substring(valStart).Trim();
                if (!int.TryParse(valStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val)) continue;
                v[prefix + seg + "_Minute"] += val; v[prefix + seg + "_Times"] += 1;
                var totalKey = prefix == "Late" ? "TotalLate" : "TotalEarly";
                v[totalKey + "_Minute"] += val; v[totalKey + "_Times"] += 1;
            }
        }

        /* ==================== 导出数据行（月报） ==================== */

        public static List<string[]> FetchExportRows(SqlSession db, AttAccountCtx ctx, string userNo, KqFilterRequest f, out List<string> headers, out Dictionary<string, string> colTitles, List<Dictionary<string, object>> rawDictOut = null)
        {
            f = f ?? new KqFilterRequest();
            if (!ResolveRangeForMonth(db, ctx, f.Month, f.DateBgn, f.DateEnd, out var bgn, out var end, out var msg)) throw new InvalidOperationException(msg);
            var baseSql = BuildMonthQueryBase(userNo, ctx, db, f, out var p);
            var rows = db.QueryRows(baseSql + " ORDER BY ISNULL(p.Person_No,''), p.Person_ID", p).Select(r => MapMonthlyItem(r, ctx.AccountCode)).ToList();
            if (rawDictOut != null) rawDictOut.AddRange(rows);
            var metaCols = ColumnMeta(db);
            var allCols = new List<KeyValuePair<string, string>>();
            allCols.Add(new KeyValuePair<string, string>("personNo", "人员编号"));
            allCols.Add(new KeyValuePair<string, string>("personName", "姓名"));
            allCols.Add(new KeyValuePair<string, string>("deptName", "部门"));
            allCols.Add(new KeyValuePair<string, string>("className", "班次"));
            foreach (var mc in metaCols) allCols.Add(new KeyValuePair<string, string>(mc.Key, mc.Title));
            var titleMap = allCols.ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
            colTitles = titleMap;

            var defKeys = new List<string> { "personNo", "personName", "deptName", "className", "mustWorkHour", "mustWorkDays", "factWorkHour", "factWorkDays", "absentWorkHour", "overtimeHour", "overrestHour", "overholidayHour", "totalLateMinute", "totalLateTimes", "totalEarlyMinute", "totalEarlyTimes", "totalLeaveHour", "totalLeaveDays" };
            var keys = KqReportDaily.ResolveColumnKeys(f.Columns, allCols.Select(x => x.Key).ToList(), defKeys);
            headers = keys.Select(k => titleMap[k]).ToList();
            return rows.Select(r => keys.Select(k =>
            {
                if (!r.TryGetValue(k, out var v) || v == null) return "—";
                if (k.EndsWith("Hour", StringComparison.OrdinalIgnoreCase) || k.EndsWith("Days", StringComparison.OrdinalIgnoreCase) || k.EndsWith("Minute", StringComparison.OrdinalIgnoreCase))
                    return KqCommon.FormatNum(KqCommon.Dbl(v), 2);
                return Convert.ToString(v, CultureInfo.InvariantCulture);
            }).ToArray()).ToList();
        }
    }
}
