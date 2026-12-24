using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>加班登记：KQ_Overtime 列表（含筛选区间汇总与人员期间累计）、新增/修改/删除；工时必须 0&lt;h&lt;=24，同人同日唯一。</summary>
    public static class AttendanceExceptionOvertime
    {
        private const string Table = Exc.TableOvertime;

        private const string BaseSelect = @"
SELECT b.ID_KEY, b.Person_ID, b.Over_Date, b.Over_Hour, b.Remark, b.User_No, b.Update_Date,
       ISNULL(sp.Person_No,'') AS Person_No, ISNULL(sp.Person_Name,'') AS Person_Name, ISNULL(sp.Card_No,'') AS Card_No,
       ISNULL(sp.Dept_ID,0) AS Dept_ID, ISNULL(d.Dept_Name,'') AS Dept_Name,
       CASE WHEN EXISTS(SELECT 1 FROM dbo.BS_KqExceptionLog lg WHERE lg.Bill_Table='KQ_Overtime' AND lg.Bill_ID=b.ID_KEY AND lg.Source=2) THEN 'BS' ELSE 'CS' END AS Source
  FROM dbo.KQ_Overtime b
  LEFT JOIN dbo.ST_Person sp ON sp.Person_ID=b.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID=sp.Dept_ID";

        private class OvertimeInput
        {
            public int PersonId; public DateTime Date; public string DateText; public double OverHour; public string Remark;
        }

        private static Dictionary<string, object> MapRow(Dictionary<string, object> r, Exc.AuditEnv env, HashSet<int> audited)
        {
            var id = Att.Int(r["ID_KEY"]); var source = Att.Str(r["Source"]); var hour = Exc.ColumnDouble(r, "Over_Hour");
            var isAudited = env.Enabled && audited.Contains(id);
            return new Dictionary<string, object>
            {
                { "idKey", id }, { "personId", Att.Int(r["Person_ID"]) }, { "personNo", Att.Str(r["Person_No"]) }, { "personName", Att.Str(r["Person_Name"]) },
                { "cardNo", Att.Str(r["Card_No"]) }, { "deptId", Att.Int(r["Dept_ID"]) }, { "deptName", Att.Str(r["Dept_Name"]) },
                { "overDate", Att.Str(r["Over_Date"]) }, { "date", Att.Str(r["Over_Date"]) }, { "overHour", hour }, { "outOfBsRange", hour <= 0 || hour > 24 },
                { "remark", r["Remark"] == null ? string.Empty : Att.Str(r["Remark"]) }, { "userNo", r["User_No"] == null ? string.Empty : Att.Str(r["User_No"]) },
                { "updateDate", Exc.ApiDateTime(r["Update_Date"]) }, { "source", source }, { "sourceText", Exc.SourceText(source, Table, null, string.Empty) },
                { "audited", isAudited }, { "auditState", env.Enabled ? (isAudited ? 1 : 0) : 0 }, { "auditText", env.Enabled ? (isAudited ? "已审核" : "未审核") : "未启用" },
                { "locked", isAudited }, { "effective", env.Enabled ? isAudited : true },
            };
        }

        public static AttResult List(string kqAccount, string userNo, int? deptId, string dateBgn, string dateEnd, string keyword, string source, int? auditState, int? personId, int page, int pageSize)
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
                    return AttResult.Success(new { items = new object[0], total = 0, page, pageSize, auditEnabled = env.Enabled, auditDegraded = env.Degraded, auditWarning = env.Warning, summary = new { count = 0, totalHours = 0.0, personCount = 0 } });
                var raw = db.QueryRows(BaseSelect + " ORDER BY b.Over_Date DESC, b.ID_KEY DESC").Select(r => MapRow(r, env, new HashSet<int>())).ToList();
                var kw = (keyword ?? string.Empty).Trim(); var dBgn = (dateBgn ?? string.Empty).Trim(); var dEnd = (dateEnd ?? string.Empty).Trim();
                raw = raw.Where(x =>
                    (scope == null || scope.Contains(Convert.ToInt32(x["deptId"]))) &&
                    (personId == null || Convert.ToInt32(x["personId"]) == personId.Value) &&
                    (dBgn.Length == 0 || string.CompareOrdinal(Convert.ToString(x["overDate"]), dBgn) >= 0) &&
                    (dEnd.Length == 0 || string.CompareOrdinal(Convert.ToString(x["overDate"]), dEnd) <= 0) &&
                    Exc.MatchesSource(Convert.ToString(x["source"]), source) &&
                    (kw.Length == 0 || (Convert.ToString(x["personNo"]) + " " + Convert.ToString(x["personName"]) + " " + Convert.ToString(x["cardNo"])).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                ).ToList();
                if (env.Enabled && auditState.HasValue) raw = raw.Where(x => Convert.ToInt32(x["auditState"]) == (auditState.Value == 1 ? 1 : 0)).ToList();
                var personTotals = raw.GroupBy(x => Convert.ToInt32(x["personId"])).ToDictionary(g => g.Key, g => Math.Round(g.Sum(x => Convert.ToDouble(x["overHour"])), 2));
                var total = raw.Count;
                var pageRows = raw.Skip((page - 1) * pageSize).Take(pageSize).ToList();
                var audited = env.Enabled ? Exc.LoadAuditedIds(db, Table, pageRows.Select(x => Convert.ToInt32(x["idKey"]))) : new HashSet<int>();
                foreach (var x in pageRows)
                {
                    var isAudited = env.Enabled && audited.Contains(Convert.ToInt32(x["idKey"]));
                    x["audited"] = isAudited; x["auditState"] = env.Enabled ? (isAudited ? 1 : 0) : 0;
                    x["auditText"] = env.Enabled ? (isAudited ? "已审核" : "未审核") : "未启用";
                    x["locked"] = isAudited; x["effective"] = env.Enabled ? isAudited : true;
                    double pt; personTotals.TryGetValue(Convert.ToInt32(x["personId"]), out pt); x["personPeriodHours"] = pt;
                }
                var summary = new { count = raw.Count, totalHours = Math.Round(raw.Sum(x => Convert.ToDouble(x["overHour"])), 2), personCount = personTotals.Count };
                return AttResult.Success(new { items = pageRows, total, page, pageSize, auditEnabled = env.Enabled, auditDegraded = env.Degraded, auditWarning = env.Warning, summary }, env.Warning);
            }
        }

        private static AttResult Validate(SqlSession db, AttOvertimeRequest req, AttAccountCtx ctx, string userNo, out OvertimeInput input, out Exc.PersonCtx person, out string warning)
        {
            input = new OvertimeInput(); person = null; warning = null;
            if (req == null) return AttResult.Fail(400, Exc.CodeParam, "请求内容不能为空");
            var fail = Exc.ValidatePerson(db, req.PersonId, userNo, out person);
            if (fail != null) return fail;
            fail = Exc.ValidateDate(req.OverDate, ctx, "加班日期");
            if (fail != null) return fail;
            input.PersonId = req.PersonId; input.Date = Exc.ParseDateText(req.OverDate).Value; input.DateText = Att.DateText(input.Date);
            if (!req.OverHour.HasValue || double.IsNaN(req.OverHour.Value) || double.IsInfinity(req.OverHour.Value) || req.OverHour.Value <= 0 || req.OverHour.Value > 24)
                return AttResult.Fail(400, Exc.CodeParam, "加班工时必填，且必须大于 0 小时、不超过 24 小时");
            input.OverHour = Math.Round(req.OverHour.Value, 2);
            input.Remark = (req.Remark ?? string.Empty).Trim();
            if (Att.DbLen(input.Remark) > 100) return AttResult.Fail(400, Exc.CodeParam, "备注长度不能超过 100 字节");
            var cls = Exc.EffectiveClassNo(db, input.PersonId, person.ClassNo, input.DateText, true);
            if (cls.Length == 0 || !Exc.ClassExists(db, cls)) warning = "当日无排班（加班登记不要求工作日，可继续保存）";
            return null;
        }

        private static string Snapshot(OvertimeInput x)
        {
            return Exc.Snap("Person_ID", x.PersonId, "Over_Date", x.DateText, "Over_Hour", Exc.Round2(x.OverHour), "Remark", x.Remark);
        }

        private static string SnapshotRow(Dictionary<string, object> r)
        {
            return Exc.Snap("Person_ID", Att.Int(r["Person_ID"]), "Over_Date", Exc.ColumnText(r, "Over_Date"), "Over_Hour", Exc.Round2(Exc.ColumnDouble(r, "Over_Hour")), "Remark", Exc.ColumnText(r, "Remark"));
        }

        private static int FindDuplicate(SqlSession db, int personId, string date, int? excludeId)
        {
            var sql = "SELECT TOP 1 ID_KEY FROM dbo.KQ_Overtime WITH (UPDLOCK, ROWLOCK) WHERE Person_ID=@p AND Over_Date=@d" + (excludeId.HasValue ? " AND ID_KEY<>@ex" : "") + " ORDER BY ID_KEY";
            object v = excludeId.HasValue
                ? db.Scalar(sql, SqlSession.P("@p", personId), SqlSession.P("@d", date), SqlSession.P("@ex", excludeId.Value))
                : db.Scalar(sql, SqlSession.P("@p", personId), SqlSession.P("@d", date));
            return v == null ? 0 : Att.Int(v);
        }

        public static AttResult Create(AttOvertimeRequest req, string kqAccount, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                OvertimeInput input; Exc.PersonCtx person; string warning;
                fail = Validate(db, req, ctx, userNo, out input, out person, out warning);
                if (fail != null) return fail;
                var lockRes = "KQ.Exception.Person." + input.PersonId.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var dup = FindDuplicate(db, input.PersonId, input.DateText, null);
                        if (dup > 0) { db.Rollback(); return AttResult.Fail(409, Exc.CodeOvertimeDup, "该人员当日已登记加班（ID_KEY=" + dup + "），请勿重复登记", new { existingId = dup }); }
                        var id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_Overtime(Person_ID, Over_Date, Over_Hour, Remark, User_No, Update_Date)
VALUES (@p, @d, @h, @r, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                            SqlSession.P("@p", input.PersonId), SqlSession.P("@d", input.DateText), SqlSession.P("@h", input.OverHour),
                            SqlSession.P("@r", input.Remark.Length == 0 ? null : input.Remark), SqlSession.P("@u", Att.Cut(userNo, 20))), CultureInfo.InvariantCulture);
                        Exc.WriteLog(db, Table, id, 1, "*", null, Snapshot(input), 2, userNo, "BS 新增加班登记");
                        var needRecalc = Exc.NeedRecalc(db, input.PersonId, input.Date);
                        Att.Audit(db, userNo, "exception", "create", Table, id.ToString(CultureInfo.InvariantCulture), null, Snapshot(input), "新增加班登记");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new { idKey = id, needRecalc, auditEnabled = env.Enabled, effective = !env.Enabled,
                            warning = Exc.MergeWarnings(warning, recalc, env.Enabled ? "新增单据为未审核状态，审核通过后才参与考勤计算" : null), message = "加班登记已保存" }, recalc, "加班登记已保存");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        public static AttResult Update(int id, AttOvertimeRequest req, string kqAccount, string userNo, string unlockToken)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                var old = Exc.LoadBillRow(db, Table, id);
                if (old == null) return AttResult.Fail(404, "40401", "加班记录不存在或已被删除");
                long tokenLogId;
                fail = Exc.CheckAuditedWrite(db, env, Table, id, unlockToken, userNo, out tokenLogId);
                if (fail != null) return fail;
                OvertimeInput input; Exc.PersonCtx person; string warning;
                fail = Validate(db, req, ctx, userNo, out input, out person, out warning);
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
                        if (dup > 0 && dup != id) { db.Rollback(); return AttResult.Fail(409, Exc.CodeOvertimeDup, "该人员当日已登记加班（ID_KEY=" + dup + "），请勿重复登记", new { existingId = dup }); }
                        var affected = db.Exec("UPDATE dbo.KQ_Overtime SET Person_ID=@p, Over_Date=@d, Over_Hour=@h, Remark=@r, User_No=@u, Update_Date=GETDATE() WHERE ID_KEY=@id",
                            SqlSession.P("@p", input.PersonId), SqlSession.P("@d", input.DateText), SqlSession.P("@h", input.OverHour),
                            SqlSession.P("@r", input.Remark.Length == 0 ? null : input.Remark), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@id", id));
                        if (affected != 1) throw new InvalidOperationException("加班登记修改影响行数为 " + affected);
                        Exc.ConsumeUnlockToken(db, tokenLogId, userNo);
                        Exc.WriteLog(db, Table, id, 2, "PersonId,OverDate,OverHour,Remark", oldSnap, newSnap, 2, userNo, "BS 修改加班登记" + (tokenLogId > 0 ? "（已审核单据已解锁授权）" : string.Empty));
                        var needRecalc = Exc.NeedRecalc(db, input.PersonId, input.Date);
                        Att.Audit(db, userNo, "exception", "update", Table, id.ToString(CultureInfo.InvariantCulture), oldSnap, newSnap, "修改加班登记");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new { idKey = id, needRecalc, auditEnabled = env.Enabled, effective = env.Enabled ? Exc.IsAudited(db, Table, id) : true,
                            warning = Exc.MergeWarnings(warning, recalc, tokenLogId > 0 ? "已审核单据经解锁授权修改，修改后需重新审核" : (env.Enabled ? "修改后需重新审核" : null)), message = "加班登记已修改" }, recalc, "加班登记已修改");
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
                if (old == null) return AttResult.Fail(404, "40401", "加班记录不存在或已被删除");
                long tokenLogId;
                fail = Exc.CheckAuditedWrite(db, env, Table, id, unlockToken, userNo, out tokenLogId);
                if (fail != null) return fail;
                var oldSnap = SnapshotRow(old);
                var pid = Att.Int(old["Person_ID"]); var date = Exc.ParseDateText(Exc.ColumnText(old, "Over_Date"));
                var lockRes = "KQ.Exception.Person." + pid.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var affected = db.Exec("DELETE FROM dbo.KQ_Overtime WHERE ID_KEY=@id", SqlSession.P("@id", id));
                        if (affected != 1) throw new InvalidOperationException("加班登记删除影响行数为 " + affected);
                        Exc.ConsumeUnlockToken(db, tokenLogId, userNo);
                        Exc.WriteLog(db, Table, id, 3, "*", oldSnap, null, 2, userNo, "BS 删除加班登记");
                        var needRecalc = date.HasValue && Exc.NeedRecalc(db, pid, date.Value);
                        Att.Audit(db, userNo, "exception", "delete", Table, id.ToString(CultureInfo.InvariantCulture), oldSnap, null, "删除加班登记");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new { idKey = id, deleted = true, needRecalc, warning = Exc.MergeWarnings(recalc, tokenLogId > 0 ? "已审核单据经解锁授权删除" : null), message = "加班登记已删除" }, recalc, "加班登记已删除");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        /* ==================== 批量 ==================== */

        public static AttResult BatchPreview(AttExtraBatchRequest req, string kqAccount, string userNo)
            => AttendanceExceptionBatchExtra.BatchPreview("overtime", req, kqAccount, userNo);

        public static AttResult Batch(AttExtraBatchRequest req, string kqAccount, string userNo)
            => AttendanceExceptionBatchExtra.Batch("overtime", req, kqAccount, userNo);
    }
}
