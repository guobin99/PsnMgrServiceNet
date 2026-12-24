using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>调休补班：KQ_AdjustRest 单人 CRUD 与批量登记（默认不跳过休息日；已存在跳过并分列计数；>500 条转异步作业）。</summary>
    public static class AttendanceExceptionRest
    {
        private const string Table = Exc.TableAdjustRest;

        private const string BaseSelect = @"
SELECT b.ID_KEY, b.Person_ID, b.Adjust_Date, b.Adjust_Class, b.Adjust_Hour, b.Remark, b.User_No, b.Update_Date,
       ISNULL(sp.Person_No,'') AS Person_No, ISNULL(sp.Person_Name,'') AS Person_Name, ISNULL(sp.Card_No,'') AS Card_No,
       ISNULL(sp.Dept_ID,0) AS Dept_ID, ISNULL(d.Dept_Name,'') AS Dept_Name,
       CASE WHEN EXISTS(SELECT 1 FROM dbo.BS_KqExceptionLog lg WHERE lg.Bill_Table='KQ_AdjustRest' AND lg.Bill_ID=b.ID_KEY AND lg.Source=2) THEN 'BS' ELSE 'CS' END AS Source
  FROM dbo.KQ_AdjustRest b
  LEFT JOIN dbo.ST_Person sp ON sp.Person_ID=b.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID=sp.Dept_ID";

        private class RestInput
        {
            public int PersonId; public DateTime Date; public string DateText; public int AdjustClass; public double AdjustHour; public string Remark;
        }

        private class BatchCtx
        {
            public DateTime Bgn, End; public int Days; public List<int> PersonIds; public List<Exc.PersonCtx> Valid; public List<int> Invalid;
            public int AdjustClass; public double Hour; public bool SkipRest; public string Remark; public string RequestHash; public string ParamDesc;
            public int TotalSlots; public List<string> Warnings = new List<string>();
        }

        public static string ClassText(int adjustClass)
        {
            return adjustClass == 1 ? "调为上班" : "调为休息";
        }

        private static Dictionary<string, object> MapRow(Dictionary<string, object> r, Exc.AuditEnv env, HashSet<int> audited)
        {
            var id = Att.Int(r["ID_KEY"]); var source = Att.Str(r["Source"]); var cls = Att.Int(r["Adjust_Class"]); var hour = Exc.ColumnDouble(r, "Adjust_Hour");
            var isAudited = env.Enabled && audited.Contains(id);
            return new Dictionary<string, object>
            {
                { "idKey", id }, { "personId", Att.Int(r["Person_ID"]) }, { "personNo", Att.Str(r["Person_No"]) }, { "personName", Att.Str(r["Person_Name"]) },
                { "cardNo", Att.Str(r["Card_No"]) }, { "deptId", Att.Int(r["Dept_ID"]) }, { "deptName", Att.Str(r["Dept_Name"]) },
                { "adjustDate", Att.Str(r["Adjust_Date"]) }, { "date", Att.Str(r["Adjust_Date"]) }, { "adjustClass", cls },
                { "adjustClassText", ClassText(cls) }, { "adjustHour", hour }, { "hourText", hour == 0 ? "整天" : Math.Round(hour, 2).ToString("0.##", CultureInfo.InvariantCulture) + " 小时" },
                { "remark", r["Remark"] == null ? string.Empty : Att.Str(r["Remark"]) }, { "userNo", r["User_No"] == null ? string.Empty : Att.Str(r["User_No"]) },
                { "updateDate", Exc.ApiDateTime(r["Update_Date"]) }, { "source", source }, { "sourceText", Exc.SourceText(source, Table, null, string.Empty) },
                { "audited", isAudited }, { "auditState", env.Enabled ? (isAudited ? 1 : 0) : 0 }, { "auditText", env.Enabled ? (isAudited ? "已审核" : "未审核") : "未启用" },
                { "locked", isAudited }, { "effective", env.Enabled ? isAudited : true },
            };
        }

        public static AttResult List(string kqAccount, string userNo, int? deptId, string dateBgn, string dateEnd, string keyword, int? adjustClass, string source, int? auditState, int? personId, int page, int pageSize)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Att.RequireAccount(db, kqAccount, false, out ctx);
                if (fail != null) return fail;
                page = Math.Max(1, page); pageSize = Math.Max(1, Math.Min(200, pageSize <= 0 ? 20 : pageSize));
                var env = Exc.LoadAuditEnv(db);
                var scope = Exc.ListScopeDepts(db, userNo, deptId);
                if (scope != null && scope.Count == 0)
                    return AttResult.Success(new { items = new object[0], total = 0, page, pageSize, auditEnabled = env.Enabled, auditDegraded = env.Degraded, auditWarning = env.Warning });
                var raw = db.QueryRows(BaseSelect + " ORDER BY b.Adjust_Date DESC, b.ID_KEY DESC").Select(r => MapRow(r, env, new HashSet<int>())).ToList();
                var kw = (keyword ?? string.Empty).Trim(); var dBgn = (dateBgn ?? string.Empty).Trim(); var dEnd = (dateEnd ?? string.Empty).Trim();
                raw = raw.Where(x =>
                    (scope == null || scope.Contains(Convert.ToInt32(x["deptId"]))) &&
                    (personId == null || Convert.ToInt32(x["personId"]) == personId.Value) &&
                    (dBgn.Length == 0 || string.CompareOrdinal(Convert.ToString(x["adjustDate"]), dBgn) >= 0) &&
                    (dEnd.Length == 0 || string.CompareOrdinal(Convert.ToString(x["adjustDate"]), dEnd) <= 0) &&
                    (adjustClass == null || Convert.ToInt32(x["adjustClass"]) == adjustClass.Value) &&
                    Exc.MatchesSource(Convert.ToString(x["source"]), source) &&
                    (kw.Length == 0 || (Convert.ToString(x["personNo"]) + " " + Convert.ToString(x["personName"]) + " " + Convert.ToString(x["cardNo"])).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                ).ToList();
                if (env.Enabled && auditState.HasValue) raw = raw.Where(x => Convert.ToInt32(x["auditState"]) == (auditState.Value == 1 ? 1 : 0)).ToList();
                var total = raw.Count;
                var pageRows = raw.Skip((page - 1) * pageSize).Take(pageSize).ToList();
                var audited = env.Enabled ? Exc.LoadAuditedIds(db, Table, pageRows.Select(x => Convert.ToInt32(x["idKey"]))) : new HashSet<int>();
                foreach (var x in pageRows)
                {
                    var isAudited = env.Enabled && audited.Contains(Convert.ToInt32(x["idKey"]));
                    x["audited"] = isAudited; x["auditState"] = env.Enabled ? (isAudited ? 1 : 0) : 0;
                    x["auditText"] = env.Enabled ? (isAudited ? "已审核" : "未审核") : "未启用";
                    x["locked"] = isAudited; x["effective"] = env.Enabled ? isAudited : true;
                }
                return AttResult.Success(new { items = pageRows, total, page, pageSize, auditEnabled = env.Enabled, auditDegraded = env.Degraded, auditWarning = env.Warning }, env.Warning);
            }
        }

        private static AttResult ValidateSingle(SqlSession db, AttRestAdjustRequest req, AttAccountCtx ctx, string userNo, out RestInput input)
        {
            input = new RestInput();
            if (req == null) return AttResult.Fail(400, Exc.CodeParam, "请求内容不能为空");
            Exc.PersonCtx person;
            var fail = Exc.ValidatePerson(db, req.PersonId, userNo, out person);
            if (fail != null) return fail;
            fail = Exc.ValidateDate(req.AdjustDate, ctx, "调休/补班日期");
            if (fail != null) return fail;
            input.PersonId = req.PersonId; input.Date = Exc.ParseDateText(req.AdjustDate).Value; input.DateText = Att.DateText(input.Date);
            if (!req.AdjustClass.HasValue || (req.AdjustClass.Value != 0 && req.AdjustClass.Value != 1))
                return AttResult.Fail(400, Exc.CodeParam, "类别只能为 0（调为休息）或 1（调为上班）");
            input.AdjustClass = req.AdjustClass.Value;
            var hour = req.AdjustHour ?? 0;
            if (double.IsNaN(hour) || double.IsInfinity(hour) || hour < 0 || hour > 24)
                return AttResult.Fail(400, Exc.CodeParam, "调休/补班时长须在 0–24 小时之间（0 表示整天）");
            input.AdjustHour = Math.Round(hour, 2);
            input.Remark = (req.Remark ?? string.Empty).Trim();
            if (Att.DbLen(input.Remark) > 100) return AttResult.Fail(400, Exc.CodeParam, "备注长度不能超过 100 字节");
            return null;
        }

        private static string Snapshot(RestInput x)
        {
            return Exc.Snap("Person_ID", x.PersonId, "Adjust_Date", x.DateText, "Adjust_Class", x.AdjustClass, "Adjust_Hour", Exc.Round2(x.AdjustHour), "Remark", x.Remark);
        }

        private static string SnapshotRow(Dictionary<string, object> r)
        {
            return Exc.Snap("Person_ID", Att.Int(r["Person_ID"]), "Adjust_Date", Exc.ColumnText(r, "Adjust_Date"), "Adjust_Class", Att.Int(r["Adjust_Class"]),
                "Adjust_Hour", Exc.Round2(Exc.ColumnDouble(r, "Adjust_Hour")), "Remark", Exc.ColumnText(r, "Remark"));
        }

        private static int FindDuplicate(SqlSession db, int personId, string date, int? excludeId)
        {
            var sql = "SELECT TOP 1 ID_KEY FROM dbo.KQ_AdjustRest WITH (UPDLOCK, ROWLOCK) WHERE Person_ID=@p AND Adjust_Date=@d" + (excludeId.HasValue ? " AND ID_KEY<>@ex" : "") + " ORDER BY ID_KEY";
            object v = excludeId.HasValue
                ? db.Scalar(sql, SqlSession.P("@p", personId), SqlSession.P("@d", date), SqlSession.P("@ex", excludeId.Value))
                : db.Scalar(sql, SqlSession.P("@p", personId), SqlSession.P("@d", date));
            return v == null ? 0 : Att.Int(v);
        }

        public static AttResult Create(AttRestAdjustRequest req, string kqAccount, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                RestInput input;
                fail = ValidateSingle(db, req, ctx, userNo, out input);
                if (fail != null) return fail;
                var lockRes = "KQ.Exception.Person." + input.PersonId.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var dup = FindDuplicate(db, input.PersonId, input.DateText, null);
                        if (dup > 0) { db.Rollback(); return AttResult.Fail(409, Exc.CodeRestDup, "该人员当日已有调休/补班记录（ID_KEY=" + dup + "），请勿重复登记", new { existingId = dup }); }
                        var id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_AdjustRest(Person_ID, Adjust_Date, Adjust_Class, Adjust_Hour, Remark, User_No, Update_Date)
VALUES (@p, @d, @c, @h, @r, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                            SqlSession.P("@p", input.PersonId), SqlSession.P("@d", input.DateText), SqlSession.P("@c", input.AdjustClass), SqlSession.P("@h", input.AdjustHour),
                            SqlSession.P("@r", input.Remark.Length == 0 ? null : input.Remark), SqlSession.P("@u", Att.Cut(userNo, 20))), CultureInfo.InvariantCulture);
                        Exc.WriteLog(db, Table, id, 1, "*", null, Snapshot(input), 2, userNo, "BS 新增调休补班");
                        var needRecalc = Exc.NeedRecalc(db, input.PersonId, input.Date);
                        Att.Audit(db, userNo, "exception", "create", Table, id.ToString(CultureInfo.InvariantCulture), null, Snapshot(input), "新增调休补班");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new { idKey = id, needRecalc, auditEnabled = env.Enabled, effective = !env.Enabled,
                            warning = Exc.MergeWarnings(recalc, env.Enabled ? "新增单据为未审核状态，审核通过后才参与考勤计算" : null), message = "调休补班已保存" }, recalc, "调休补班已保存");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        public static AttResult Update(int id, AttRestAdjustRequest req, string kqAccount, string userNo, string unlockToken)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                var old = Exc.LoadBillRow(db, Table, id);
                if (old == null) return AttResult.Fail(404, "40401", "调休补班记录不存在或已被删除");
                long tokenLogId;
                fail = Exc.CheckAuditedWrite(db, env, Table, id, unlockToken, userNo, out tokenLogId);
                if (fail != null) return fail;
                RestInput input;
                fail = ValidateSingle(db, req, ctx, userNo, out input);
                if (fail != null) return fail;
                var oldSnap = SnapshotRow(old); var newSnap = Snapshot(input);
                var lockRes = "KQ.Exception.Person." + input.PersonId.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var dup = FindDuplicate(db, input.PersonId, input.DateText, id);
                        if (dup > 0 && dup != id) { db.Rollback(); return AttResult.Fail(409, Exc.CodeRestDup, "该人员当日已有调休/补班记录（ID_KEY=" + dup + "），请勿重复登记", new { existingId = dup }); }
                        var affected = db.Exec("UPDATE dbo.KQ_AdjustRest SET Person_ID=@p, Adjust_Date=@d, Adjust_Class=@c, Adjust_Hour=@h, Remark=@r, User_No=@u, Update_Date=GETDATE() WHERE ID_KEY=@id",
                            SqlSession.P("@p", input.PersonId), SqlSession.P("@d", input.DateText), SqlSession.P("@c", input.AdjustClass), SqlSession.P("@h", input.AdjustHour),
                            SqlSession.P("@r", input.Remark.Length == 0 ? null : input.Remark), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@id", id));
                        if (affected != 1) throw new InvalidOperationException("调休补班修改影响行数为 " + affected);
                        Exc.ConsumeUnlockToken(db, tokenLogId, userNo);
                        Exc.WriteLog(db, Table, id, 2, "PersonId,AdjustDate,AdjustClass,AdjustHour,Remark", oldSnap, newSnap, 2, userNo, "BS 修改调休补班" + (tokenLogId > 0 ? "（已审核单据已解锁授权）" : string.Empty));
                        var needRecalc = Exc.NeedRecalc(db, input.PersonId, input.Date);
                        Att.Audit(db, userNo, "exception", "update", Table, id.ToString(CultureInfo.InvariantCulture), oldSnap, newSnap, "修改调休补班");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new { idKey = id, needRecalc, auditEnabled = env.Enabled, effective = env.Enabled ? Exc.IsAudited(db, Table, id) : true,
                            warning = Exc.MergeWarnings(recalc, tokenLogId > 0 ? "已审核单据经解锁授权修改，修改后需重新审核" : (env.Enabled ? "修改后需重新审核" : null)), message = "调休补班已修改" }, recalc, "调休补班已修改");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        public static AttResult Delete(int id, AttExceptionDeleteRequest req, string kqAccount, string userNo, string unlockToken)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                var old = Exc.LoadBillRow(db, Table, id);
                if (old == null) return AttResult.Fail(404, "40401", "调休补班记录不存在或已被删除");
                long tokenLogId;
                fail = Exc.CheckAuditedWrite(db, env, Table, id, unlockToken, userNo, out tokenLogId);
                if (fail != null) return fail;
                var oldSnap = SnapshotRow(old);
                var pid = Att.Int(old["Person_ID"]); var date = Exc.ParseDateText(Exc.ColumnText(old, "Adjust_Date"));
                var lockRes = "KQ.Exception.Person." + pid.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var affected = db.Exec("DELETE FROM dbo.KQ_AdjustRest WHERE ID_KEY=@id", SqlSession.P("@id", id));
                        if (affected != 1) throw new InvalidOperationException("调休补班删除影响行数为 " + affected);
                        Exc.ConsumeUnlockToken(db, tokenLogId, userNo);
                        Exc.WriteLog(db, Table, id, 3, "*", oldSnap, null, 2, userNo, "BS 删除调休补班");
                        var needRecalc = date.HasValue && Exc.NeedRecalc(db, pid, date.Value);
                        Att.Audit(db, userNo, "exception", "delete", Table, id.ToString(CultureInfo.InvariantCulture), oldSnap, null, "删除调休补班");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new { idKey = id, deleted = true, needRecalc, warning = Exc.MergeWarnings(recalc, tokenLogId > 0 ? "已审核单据经解锁授权删除" : null), message = "调休补班已删除" }, recalc, "调休补班已删除");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        /* ==================== 批量 ==================== */

        private static AttResult BuildBatch(SqlSession db, AttRestBatchRequest req, AttAccountCtx ctx, string userNo, out BatchCtx bctx)
        {
            bctx = new BatchCtx();
            if (req == null) return AttResult.Fail(400, Exc.CodeParam, "请求内容不能为空");
            DateTime bgn, end;
            if (!Att.IsDate((req.DateBgn ?? string.Empty).Trim(), out bgn) || !Att.IsDate((req.DateEnd ?? string.Empty).Trim(), out end))
                return AttResult.Fail(400, Exc.CodeBatchParam, "批量调休补班的起止日期格式应为 yyyy-MM-dd");
            if (end < bgn) return AttResult.Fail(400, Exc.CodeBatchParam, "结束日期不能早于开始日期");
            if (!Exc.InAccount(ctx, bgn) || !Exc.InAccount(ctx, end)) return AttResult.Fail(409, Exc.CodeDate, "批量调休补班起止日期必须落在当前账套区间内");
            bctx.Bgn = bgn; bctx.End = end; bctx.Days = (end - bgn).Days + 1;
            if (bctx.Days > 366) return AttResult.Fail(400, Exc.CodeBatchParam, "单次日期跨度不能超过 366 天");
            var ids = (req.PersonIds ?? new List<int>()).Where(i => i > 0).Distinct().ToList();
            if (ids.Count == 0) return AttResult.Fail(400, Exc.CodeBatchParam, "请至少选择一名人员");
            if (ids.Count > 5000) return AttResult.Fail(400, Exc.CodeBatchParam, "单次批量登记人员不能超过 5000 人");
            bctx.PersonIds = ids;
            if (!req.AdjustClass.HasValue || (req.AdjustClass.Value != 0 && req.AdjustClass.Value != 1))
                return AttResult.Fail(400, Exc.CodeParam, "类别只能为 0（调为休息）或 1（调为上班）");
            bctx.AdjustClass = req.AdjustClass.Value;
            var hour = req.AdjustHour ?? 0;
            if (double.IsNaN(hour) || double.IsInfinity(hour) || hour < 0 || hour > 24)
                return AttResult.Fail(400, Exc.CodeParam, "调休/补班时长须在 0–24 小时之间（0 表示整天）");
            bctx.Hour = Math.Round(hour, 2);
            bctx.SkipRest = req.SkipRestDays;
            bctx.Remark = (req.Remark ?? string.Empty).Trim();
            if (Att.DbLen(bctx.Remark) > 100) return AttResult.Fail(400, Exc.CodeParam, "备注长度不能超过 100 字节");
            bool unrestricted;
            var allowed = Att.AllowedDeptIds(db, userNo, out unrestricted);
            bctx.Valid = new List<Exc.PersonCtx>(); bctx.Invalid = new List<int>();
            foreach (var pid in ids)
            {
                var p = Exc.LoadPerson(db, pid);
                if (p == null || !p.Active) { bctx.Invalid.Add(pid); continue; }
                if (!unrestricted && !allowed.Contains(p.DeptId)) return AttResult.Fail(403, Att.CodeOutOfScope, "人员[" + p.PersonName + "]不在您的部门数据范围内，不能批量登记");
                bctx.Valid.Add(p);
            }
            if (bctx.Valid.Count == 0) return AttResult.Fail(409, Att.CodePerson, "所选人员均已停用或不存在，无法批量登记");
            bctx.TotalSlots = bctx.Valid.Count * bctx.Days;
            var raw = string.Join("|", new[] { "rest", Att.DateText(bgn), Att.DateText(end), string.Join(",", ids.OrderBy(x => x).Select(x => x.ToString(CultureInfo.InvariantCulture))),
                bctx.AdjustClass.ToString(CultureInfo.InvariantCulture), Exc.Round2(bctx.Hour), bctx.SkipRest ? "1" : "0", bctx.Remark });
            using (var sha = SHA256.Create()) bctx.RequestHash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(raw))).Replace("-", string.Empty).ToLowerInvariant();
            bctx.ParamDesc = Exc.PackParams("c", bctx.AdjustClass.ToString(CultureInfo.InvariantCulture), "h", Exc.Round2(bctx.Hour), "k", bctx.SkipRest ? "1" : "0", "r", Att.Cut(bctx.Remark, 60));
            if (bctx.SkipRest) bctx.Warnings.Add("已勾选“跳过休息日”：按 KQ_Person.Rest_Mode/Rest_Days 判定，休息日不登记");
            return null;
        }

        private class SlotInfo
        {
            public int PersonId; public string Date; public string Action; public string Message; public int ExistingId; public bool Audited;
        }

        private static List<SlotInfo> ComputeSlots(SqlSession db, BatchCtx bctx, Exc.AuditEnv env, bool lockRows)
        {
            var existing = new Dictionary<string, KeyValuePair<int, bool>>(StringComparer.OrdinalIgnoreCase);
            var rows = db.QueryRows("SELECT ID_KEY, Person_ID, Adjust_Date FROM dbo.KQ_AdjustRest" + (lockRows ? " WITH (UPDLOCK, HOLDLOCK)" : string.Empty) + " WHERE Adjust_Date>=@b AND Adjust_Date<=@e",
                SqlSession.P("@b", Att.DateText(bctx.Bgn)), SqlSession.P("@e", Att.DateText(bctx.End)));
            var audited = env.Enabled ? Exc.LoadAuditedIds(db, Table, rows.Select(r => Att.Int(r["ID_KEY"]))) : new HashSet<int>();
            foreach (var r in rows)
            {
                var id = Att.Int(r["ID_KEY"]); var key = Att.Int(r["Person_ID"]) + "|" + Att.Str(r["Adjust_Date"]);
                if (!existing.ContainsKey(key)) existing[key] = new KeyValuePair<int, bool>(id, env.Enabled && audited.Contains(id));
            }
            var list = new List<SlotInfo>();
            foreach (var p in bctx.Valid)
            {
                for (var d = bctx.Bgn; d <= bctx.End; d = d.AddDays(1))
                {
                    var ds = Att.DateText(d); var key = p.PersonId + "|" + ds;
                    if (bctx.SkipRest && Exc.IsRestDay(p, d)) list.Add(new SlotInfo { PersonId = p.PersonId, Date = ds, Action = "skipRest", Message = "休息日跳过" });
                    else if (existing.ContainsKey(key))
                    {
                        var ex = existing[key];
                        if (ex.Value) list.Add(new SlotInfo { PersonId = p.PersonId, Date = ds, Action = "skipAudited", Message = "已审核记录，跳过", ExistingId = ex.Key, Audited = true });
                        else list.Add(new SlotInfo { PersonId = p.PersonId, Date = ds, Action = "skipExisting", Message = "已存在调休/补班记录，跳过", ExistingId = ex.Key });
                    }
                    else list.Add(new SlotInfo { PersonId = p.PersonId, Date = ds, Action = "insert", Message = "将写入" });
                }
            }
            return list;
        }

        public static AttResult BatchPreview(AttRestBatchRequest req, string kqAccount, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Att.RequireAccount(db, kqAccount, false, out ctx);
                if (fail != null) return fail;
                BatchCtx bctx;
                fail = BuildBatch(db, req, ctx, userNo, out bctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                var slots = ComputeSlots(db, bctx, env, false);
                var writeFail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                return AttResult.Success(new
                {
                    dateBgn = Att.DateText(bctx.Bgn), dateEnd = Att.DateText(bctx.End), days = bctx.Days, validPersons = bctx.Valid.Count, invalidPersons = bctx.Invalid.Count, invalidPersonIds = bctx.Invalid,
                    totalSlots = bctx.TotalSlots, willInsert = slots.Count(s => s.Action == "insert"), skipExisting = slots.Count(s => s.Action == "skipExisting"),
                    skipAudited = slots.Count(s => s.Action == "skipAudited"), skipRest = slots.Count(s => s.Action == "skipRest"),
                    requestHash = bctx.RequestHash, writable = writeFail == null, noWriteReason = writeFail == null ? null : writeFail.Message,
                    estimatedAsync = slots.Count(s => s.Action == "insert") > Math.Max(1, Att.ConfigInt(db, "Kq.Exception.BatchSyncLimit", 100)),
                    samples = slots.Take(100).Select(s => new { s.PersonId, s.Date, s.Action, s.Message }).ToList(),
                    warning = Exc.MergeWarnings(bctx.Warnings.Concat(bctx.Invalid.Count > 0 ? new[] { "有 " + bctx.Invalid.Count + " 名人员已停用或不存在，执行时将跳过" } : new string[0]).ToArray()),
                });
            }
        }

        public static AttResult Batch(AttRestBatchRequest req, string kqAccount, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                BatchCtx bctx;
                fail = BuildBatch(db, req, ctx, userNo, out bctx);
                if (fail != null) return fail;
                if (!string.IsNullOrWhiteSpace(req.RequestHash) && !string.Equals(req.RequestHash.Trim(), bctx.RequestHash, StringComparison.OrdinalIgnoreCase))
                    return AttResult.Fail(409, Exc.CodeBatchParam, "执行参数与预演不一致，请重新预演后再执行");
                var env = Exc.LoadAuditEnv(db);
                var preSlots = ComputeSlots(db, bctx, env, false);
                var async = preSlots.Count(s => s.Action == "insert") > Math.Max(1, Att.ConfigInt(db, "Kq.Exception.BatchSyncLimit", 100));
                var lockRes = "KQ.Exception.Batch." + ctx.AccountCode;
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "当前账套有其他批量登记作业正在保存，请稍后重试");
                try
                {
                    if (async)
                    {
                        db.Begin();
                        try
                        {
                            var jobId = AttendanceExceptionJobs.CreateJob(db, 3, ctx.AccountCode, Att.DateText(bctx.Bgn), Att.DateText(bctx.End), null, null, bctx.ParamDesc, bctx.TotalSlots, userNo, "排队中", 0);
                            var pendingItems = new List<AttendanceExceptionJobs.JobItem>();
                            foreach (var p in bctx.Valid)
                                for (var d = bctx.Bgn; d <= bctx.End; d = d.AddDays(1))
                                    pendingItems.Add(new AttendanceExceptionJobs.JobItem { PersonId = p.PersonId, Date = Att.DateText(d), Message = "PENDING", Result = 3 });
                            AttendanceExceptionJobs.AddItems(db, jobId, pendingItems);
                            Att.Audit(db, userNo, "exception", "batch-rest", "BS_KqBatchJob", jobId.ToString(CultureInfo.InvariantCulture), null, "slots=" + bctx.TotalSlots, "批量调休补班转异步作业");
                            db.Commit();
                            return AttResult.Success(new
                            {
                                jobId, async = true, status = 0, statusText = AttendanceExceptionJobs.JobStatusText(0), total = bctx.TotalSlots, inserted = 0, skipped = 0, failed = 0,
                                requestHash = bctx.RequestHash, needRecalc = false,
                                warning = Exc.MergeWarnings(bctx.Warnings.Concat(new[] { "预计新增超过 500 条，已转后台作业分片执行，请在作业进度中查看结果" }).ToArray()),
                                message = "批量调休补班已提交后台作业",
                            });
                        }
                        catch { db.Rollback(); throw; }
                    }

                    db.Begin();
                    try
                    {
                        var slots = ComputeSlots(db, bctx, env, true);
                        var plus = slots.Where(s => s.Action == "insert").ToList();
                        var jobId = AttendanceExceptionJobs.CreateJob(db, 3, ctx.AccountCode, Att.DateText(bctx.Bgn), Att.DateText(bctx.End), null, null, bctx.ParamDesc, slots.Count, userNo, "批量调休补班同步执行", 1);
                        var slotItems = new List<AttendanceExceptionJobs.JobItem>(slots.Count);
                        foreach (var s in slots)
                        {
                            if (s.Action == "insert")
                            {
                                var id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_AdjustRest(Person_ID, Adjust_Date, Adjust_Class, Adjust_Hour, Remark, User_No, Update_Date)
VALUES (@p, @d, @c, @h, @r, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                                    SqlSession.P("@p", s.PersonId), SqlSession.P("@d", s.Date), SqlSession.P("@c", bctx.AdjustClass), SqlSession.P("@h", bctx.Hour),
                                    SqlSession.P("@r", bctx.Remark.Length == 0 ? null : bctx.Remark), SqlSession.P("@u", Att.Cut(userNo, 20))), CultureInfo.InvariantCulture);
                                Exc.WriteLog(db, Table, id, 1, "*", null, Exc.Snap("Person_ID", s.PersonId, "Adjust_Date", s.Date, "Adjust_Class", bctx.AdjustClass, "Adjust_Hour", Exc.Round2(bctx.Hour), "Remark", bctx.Remark), 2, userNo, "BS 批量调休补班");
                                slotItems.Add(new AttendanceExceptionJobs.JobItem { PersonId = s.PersonId, Date = s.Date, Message = "已写入", Result = 0, TargetId = id });
                            }
                            else slotItems.Add(new AttendanceExceptionJobs.JobItem { PersonId = s.PersonId, Date = s.Date, Message = s.Message, Result = 1, TargetId = s.ExistingId });
                        }
                        AttendanceExceptionJobs.AddItems(db, jobId, slotItems);
                        var skipExisting = slots.Count(s => s.Action == "skipExisting"); var skipAudited = slots.Count(s => s.Action == "skipAudited"); var skipRest = slots.Count(s => s.Action == "skipRest");
                        var msg = "批量调休补班完成：写入 " + plus.Count + " 条，跳过已存在 " + skipExisting + " 条、已审核 " + skipAudited + " 条、休息日 " + skipRest + " 条";
                        AttendanceExceptionJobs.RefreshCounts(db, jobId, msg);
                        var needRecalc = plus.Count > 0 && Exc.NeedRecalc(db, bctx.Valid[0].PersonId, bctx.Bgn);
                        Att.Audit(db, userNo, "exception", "batch-rest", Table, jobId.ToString(CultureInfo.InvariantCulture), null, "inserted=" + plus.Count + " skipped=" + (slots.Count - plus.Count), msg);
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        var warns = bctx.Warnings.Concat(bctx.Invalid.Count > 0 ? new[] { "有 " + bctx.Invalid.Count + " 名人员已停用或不存在，已跳过" } : new string[0]).Concat(new[] { recalc }).ToArray();
                        return AttResult.Success(new
                        {
                            jobId, async = false, status = 2, statusText = AttendanceExceptionJobs.JobStatusText(2), total = slots.Count, inserted = plus.Count,
                            skipped = skipExisting + skipAudited + skipRest, skipExisting, skipAudited, skipRest, failed = 0, invalidPersons = bctx.Invalid.Count,
                            requestHash = bctx.RequestHash, needRecalc, warning = Exc.MergeWarnings(warns), message = msg,
                        }, recalc, "批量调休补班完成");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        /* ==================== 后台作业条目 ==================== */

        public static void ExecuteJobItem(SqlSession db, Dictionary<string, string> param, long jobId, int personId, string workDate, string operatorNo, out int result, out string message)
        {
            DateTime d;
            if (!Att.IsDate(workDate, out d)) { result = 2; message = "作业明细日期无效"; return; }
            string cText, hText, kText, remark;
            param.TryGetValue("c", out cText); param.TryGetValue("h", out hText); param.TryGetValue("k", out kText); param.TryGetValue("r", out remark);
            int cls; int.TryParse(cText ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out cls);
            double hour; double.TryParse(hText ?? "0", NumberStyles.Any, CultureInfo.InvariantCulture, out hour);
            var skipRest = kText == "1";
            if (skipRest)
            {
                var p = Exc.LoadPerson(db, personId);
                if (p != null && Exc.IsRestDay(p, d)) { result = 1; message = "休息日跳过"; return; }
            }
            var existing = db.QuerySingleRow("SELECT ID_KEY FROM dbo.KQ_AdjustRest WITH (UPDLOCK, ROWLOCK) WHERE Person_ID=@p AND Adjust_Date=@d", SqlSession.P("@p", personId), SqlSession.P("@d", workDate));
            if (existing != null)
            {
                var exId = Att.Int(existing["ID_KEY"]);
                var env = Exc.LoadAuditEnv(db);
                result = 1; message = env.Enabled && Exc.IsAudited(db, Table, exId) ? "已审核记录，跳过" : "已存在调休/补班记录，跳过";
                return;
            }
            var id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_AdjustRest(Person_ID, Adjust_Date, Adjust_Class, Adjust_Hour, Remark, User_No, Update_Date)
VALUES (@p, @d, @c, @h, @r, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                SqlSession.P("@p", personId), SqlSession.P("@d", workDate), SqlSession.P("@c", cls), SqlSession.P("@h", hour),
                SqlSession.P("@r", string.IsNullOrEmpty(remark) ? null : remark), SqlSession.P("@u", Att.Cut(operatorNo, 20))), CultureInfo.InvariantCulture);
            Exc.WriteLog(db, Table, id, 1, "*", null, Exc.Snap("Person_ID", personId, "Adjust_Date", workDate, "Adjust_Class", cls, "Adjust_Hour", Exc.Round2(hour), "Remark", remark ?? string.Empty),
                2, operatorNo, "批量调休补班后台作业#" + jobId.ToString(CultureInfo.InvariantCulture));
            result = 0; message = "已写入";
        }
    }
}
