using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>补出勤补加班：KQ_FillAttend CRUD；时长强制 &gt;0 且 &lt;=24；同人同日按类别可共存；与请假/调休/加班同日冲突仅提示不阻断。</summary>
    public static class AttendanceExceptionFill
    {
        private const string Table = Exc.TableFill;

        private const string BaseSelect = @"
SELECT b.ID_KEY, b.Person_ID, b.Fill_Date, b.Fill_Class, b.Fill_Hour, b.Remark, b.User_No, b.Update_Date,
       ISNULL(sp.Person_No,'') AS Person_No, ISNULL(sp.Person_Name,'') AS Person_Name, ISNULL(sp.Card_No,'') AS Card_No,
       ISNULL(sp.Dept_ID,0) AS Dept_ID, ISNULL(d.Dept_Name,'') AS Dept_Name,
       CASE WHEN EXISTS(SELECT 1 FROM dbo.BS_KqExceptionLog lg WHERE lg.Bill_Table='KQ_FillAttend' AND lg.Bill_ID=b.ID_KEY AND lg.Source=2) THEN 'BS' ELSE 'CS' END AS Source
  FROM dbo.KQ_FillAttend b
  LEFT JOIN dbo.ST_Person sp ON sp.Person_ID=b.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID=sp.Dept_ID";

        private class FillInput
        {
            public int PersonId; public DateTime Date; public string DateText; public int FillClass; public double FillHour; public string Remark;
        }

        public static string ClassText(int fillClass)
        {
            return fillClass == 1 ? "补加班" : "补出勤";
        }

        private static Dictionary<string, object> MapRow(Dictionary<string, object> r, Exc.AuditEnv env, HashSet<int> audited)
        {
            var id = Att.Int(r["ID_KEY"]); var source = Att.Str(r["Source"]); var cls = Att.Int(r["Fill_Class"]); var hour = Exc.ColumnDouble(r, "Fill_Hour");
            var isAudited = env.Enabled && audited.Contains(id);
            return new Dictionary<string, object>
            {
                { "idKey", id }, { "personId", Att.Int(r["Person_ID"]) }, { "personNo", Att.Str(r["Person_No"]) }, { "personName", Att.Str(r["Person_Name"]) },
                { "cardNo", Att.Str(r["Card_No"]) }, { "deptId", Att.Int(r["Dept_ID"]) }, { "deptName", Att.Str(r["Dept_Name"]) },
                { "fillDate", Att.Str(r["Fill_Date"]) }, { "date", Att.Str(r["Fill_Date"]) }, { "fillClass", cls }, { "fillClassText", ClassText(cls) },
                { "fillHour", hour }, { "outOfBsRange", hour <= 0 || hour > 24 },
                { "remark", r["Remark"] == null ? string.Empty : Att.Str(r["Remark"]) }, { "userNo", r["User_No"] == null ? string.Empty : Att.Str(r["User_No"]) },
                { "updateDate", Exc.ApiDateTime(r["Update_Date"]) }, { "source", source }, { "sourceText", Exc.SourceText(source, Table, null, string.Empty) },
                { "audited", isAudited }, { "auditState", env.Enabled ? (isAudited ? 1 : 0) : 0 }, { "auditText", env.Enabled ? (isAudited ? "已审核" : "未审核") : "未启用" },
                { "locked", isAudited }, { "effective", env.Enabled ? isAudited : true },
            };
        }

        public static AttResult List(string kqAccount, string userNo, int? deptId, string dateBgn, string dateEnd, string keyword, int? fillClass, string source, int? auditState, int? personId, int page, int pageSize)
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
                var raw = db.QueryRows(BaseSelect + " ORDER BY b.Fill_Date DESC, b.ID_KEY DESC").Select(r => MapRow(r, env, new HashSet<int>())).ToList();
                var kw = (keyword ?? string.Empty).Trim(); var dBgn = (dateBgn ?? string.Empty).Trim(); var dEnd = (dateEnd ?? string.Empty).Trim();
                raw = raw.Where(x =>
                    (scope == null || scope.Contains(Convert.ToInt32(x["deptId"]))) &&
                    (personId == null || Convert.ToInt32(x["personId"]) == personId.Value) &&
                    (dBgn.Length == 0 || string.CompareOrdinal(Convert.ToString(x["fillDate"]), dBgn) >= 0) &&
                    (dEnd.Length == 0 || string.CompareOrdinal(Convert.ToString(x["fillDate"]), dEnd) <= 0) &&
                    (fillClass == null || Convert.ToInt32(x["fillClass"]) == fillClass.Value) &&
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
                    var tags = DayConflictTags(db, Convert.ToInt32(x["personId"]), Convert.ToString(x["fillDate"]), Convert.ToInt32(x["fillClass"]));
                    x["conflictTags"] = tags; x["conflictText"] = tags.Count == 0 ? string.Empty : string.Join("；", tags);
                }
                return AttResult.Success(new { items = pageRows, total, page, pageSize, auditEnabled = env.Enabled, auditDegraded = env.Degraded, auditWarning = env.Warning }, env.Warning);
            }
        }

        /// <summary>同日冲突提示（只提示不阻断）：请假、调为休息、加班登记与补加班并存、补出勤与请假并存。</summary>
        public static List<string> DayConflictTags(SqlSession db, int personId, string dateText, int fillClass)
        {
            var tags = new List<string>();
            var leaves = db.QuerySingleRow("SELECT COUNT(1) AS n, ISNULL(MAX(Kind_No),'') AS k FROM dbo.KQ_Leave WHERE Person_ID=@p AND Leave_Date=@d", SqlSession.P("@p", personId), SqlSession.P("@d", dateText));
            if (leaves != null && Att.Int(leaves["n"]) > 0) tags.Add("当日已有请假" + (fillClass == 0 ? "，补出勤可能重复计" : string.Empty));
            var rest = db.QuerySingleRow("SELECT COUNT(1) AS n FROM dbo.KQ_AdjustRest WHERE Person_ID=@p AND Adjust_Date=@d AND Adjust_Class=0", SqlSession.P("@p", personId), SqlSession.P("@d", dateText));
            if (rest != null && Att.Int(rest["n"]) > 0) tags.Add("当日已调为休息" + (fillClass == 0 ? "，补出勤可能重复计" : string.Empty));
            if (fillClass == 1)
            {
                var ot = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Overtime WHERE Person_ID=@p AND Over_Date=@d", SqlSession.P("@p", personId), SqlSession.P("@d", dateText));
                if (ot > 0) tags.Add("同日既有加班登记又有补加班，请确认是否重复");
            }
            return tags;
        }

        private static AttResult Validate(SqlSession db, AttFillRequest req, AttAccountCtx ctx, string userNo, out FillInput input)
        {
            input = new FillInput();
            if (req == null) return AttResult.Fail(400, Exc.CodeParam, "请求内容不能为空");
            Exc.PersonCtx person;
            var fail = Exc.ValidatePerson(db, req.PersonId, userNo, out person);
            if (fail != null) return fail;
            fail = Exc.ValidateDate(req.FillDate, ctx, "补出勤/补加班日期");
            if (fail != null) return fail;
            input.PersonId = req.PersonId; input.Date = Exc.ParseDateText(req.FillDate).Value; input.DateText = Att.DateText(input.Date);
            if (!req.FillClass.HasValue || (req.FillClass.Value != 0 && req.FillClass.Value != 1))
                return AttResult.Fail(400, Exc.CodeParam, "类别只能为 0（补出勤）或 1（补加班）");
            input.FillClass = req.FillClass.Value;
            if (!req.FillHour.HasValue || double.IsNaN(req.FillHour.Value) || double.IsInfinity(req.FillHour.Value) || req.FillHour.Value <= 0 || req.FillHour.Value > 24)
                return AttResult.Fail(400, Exc.CodeParam, "补计工时必填，且必须大于 0 小时、不超过 24 小时（CS 允许 0/负值，BS 已收紧）");
            input.FillHour = Math.Round(req.FillHour.Value, 2);
            input.Remark = (req.Remark ?? string.Empty).Trim();
            if (Att.DbLen(input.Remark) > 100) return AttResult.Fail(400, Exc.CodeParam, "备注长度不能超过 100 字节");
            return null;
        }

        private static string Snapshot(FillInput x)
        {
            return Exc.Snap("Person_ID", x.PersonId, "Fill_Date", x.DateText, "Fill_Class", x.FillClass, "Fill_Hour", Exc.Round2(x.FillHour), "Remark", x.Remark);
        }

        private static string SnapshotRow(Dictionary<string, object> r)
        {
            return Exc.Snap("Person_ID", Att.Int(r["Person_ID"]), "Fill_Date", Exc.ColumnText(r, "Fill_Date"), "Fill_Class", Att.Int(r["Fill_Class"]),
                "Fill_Hour", Exc.Round2(Exc.ColumnDouble(r, "Fill_Hour")), "Remark", Exc.ColumnText(r, "Remark"));
        }

        private static int FindDuplicate(SqlSession db, FillInput x, int? excludeId)
        {
            var sql = "SELECT TOP 1 ID_KEY FROM dbo.KQ_FillAttend WITH (UPDLOCK, ROWLOCK) WHERE Person_ID=@p AND Fill_Date=@d AND Fill_Class=@c" + (excludeId.HasValue ? " AND ID_KEY<>@ex" : "") + " ORDER BY ID_KEY";
            object v = excludeId.HasValue
                ? db.Scalar(sql, SqlSession.P("@p", x.PersonId), SqlSession.P("@d", x.DateText), SqlSession.P("@c", x.FillClass), SqlSession.P("@ex", excludeId.Value))
                : db.Scalar(sql, SqlSession.P("@p", x.PersonId), SqlSession.P("@d", x.DateText), SqlSession.P("@c", x.FillClass));
            return v == null ? 0 : Att.Int(v);
        }

        public static AttResult Create(AttFillRequest req, string kqAccount, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                FillInput input;
                fail = Validate(db, req, ctx, userNo, out input);
                if (fail != null) return fail;
                var lockRes = "KQ.Exception.Person." + input.PersonId.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var dup = FindDuplicate(db, input, null);
                        if (dup > 0) { db.Rollback(); return AttResult.Fail(409, Exc.CodeFillDup, "该人员当日已有" + ClassText(input.FillClass) + "记录（ID_KEY=" + dup + "），请勿重复登记", new { existingId = dup }); }
                        var tags = DayConflictTags(db, input.PersonId, input.DateText, input.FillClass);
                        var id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_FillAttend(Person_ID, Fill_Date, Fill_Class, Fill_Hour, Remark, User_No, Update_Date)
VALUES (@p, @d, @c, @h, @r, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                            SqlSession.P("@p", input.PersonId), SqlSession.P("@d", input.DateText), SqlSession.P("@c", input.FillClass), SqlSession.P("@h", input.FillHour),
                            SqlSession.P("@r", input.Remark.Length == 0 ? null : input.Remark), SqlSession.P("@u", Att.Cut(userNo, 20))), CultureInfo.InvariantCulture);
                        Exc.WriteLog(db, Table, id, 1, "*", null, Snapshot(input), 2, userNo, "BS 新增" + ClassText(input.FillClass) + (tags.Count > 0 ? "（冲突提示：" + string.Join("；", tags) + "）" : string.Empty));
                        var needRecalc = Exc.NeedRecalc(db, input.PersonId, input.Date);
                        Att.Audit(db, userNo, "exception", "create", Table, id.ToString(CultureInfo.InvariantCulture), null, Snapshot(input), "新增" + ClassText(input.FillClass) + (tags.Count > 0 ? "；" + string.Join("；", tags) : string.Empty));
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        var warns = new List<string>(tags); warns.Add(recalc);
                        if (env.Enabled) warns.Add("新增单据为未审核状态，审核通过后才参与考勤计算");
                        return AttResult.Success(new { idKey = id, needRecalc, auditEnabled = env.Enabled, effective = !env.Enabled, conflictTags = tags,
                            warning = Exc.MergeWarnings(warns.ToArray()), message = ClassText(input.FillClass) + "登记已保存" }, recalc, ClassText(input.FillClass) + "登记已保存");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        public static AttResult Update(int id, AttFillRequest req, string kqAccount, string userNo, string unlockToken)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                var old = Exc.LoadBillRow(db, Table, id);
                if (old == null) return AttResult.Fail(404, "40401", "补出勤/补加班记录不存在或已被删除");
                long tokenLogId;
                fail = Exc.CheckAuditedWrite(db, env, Table, id, unlockToken, userNo, out tokenLogId);
                if (fail != null) return fail;
                FillInput input;
                fail = Validate(db, req, ctx, userNo, out input);
                if (fail != null) return fail;
                var oldSnap = SnapshotRow(old); var newSnap = Snapshot(input);
                var lockRes = "KQ.Exception.Person." + input.PersonId.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var dup = FindDuplicate(db, input, id);
                        if (dup > 0 && dup != id) { db.Rollback(); return AttResult.Fail(409, Exc.CodeFillDup, "该人员当日已有" + ClassText(input.FillClass) + "记录（ID_KEY=" + dup + "），请勿重复登记", new { existingId = dup }); }
                        var tags = DayConflictTags(db, input.PersonId, input.DateText, input.FillClass);
                        var affected = db.Exec("UPDATE dbo.KQ_FillAttend SET Person_ID=@p, Fill_Date=@d, Fill_Class=@c, Fill_Hour=@h, Remark=@r, User_No=@u, Update_Date=GETDATE() WHERE ID_KEY=@id",
                            SqlSession.P("@p", input.PersonId), SqlSession.P("@d", input.DateText), SqlSession.P("@c", input.FillClass), SqlSession.P("@h", input.FillHour),
                            SqlSession.P("@r", input.Remark.Length == 0 ? null : input.Remark), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@id", id));
                        if (affected != 1) throw new InvalidOperationException("补出勤/补加班修改影响行数为 " + affected);
                        Exc.ConsumeUnlockToken(db, tokenLogId, userNo);
                        Exc.WriteLog(db, Table, id, 2, "PersonId,FillDate,FillClass,FillHour,Remark", oldSnap, newSnap, 2, userNo,
                            "BS 修改" + ClassText(input.FillClass) + (tokenLogId > 0 ? "（已审核单据已解锁授权）" : string.Empty) + (tags.Count > 0 ? "（冲突提示：" + string.Join("；", tags) + "）" : string.Empty));
                        var needRecalc = Exc.NeedRecalc(db, input.PersonId, input.Date);
                        Att.Audit(db, userNo, "exception", "update", Table, id.ToString(CultureInfo.InvariantCulture), oldSnap, newSnap, "修改" + ClassText(input.FillClass) + (tags.Count > 0 ? "；" + string.Join("；", tags) : string.Empty));
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        var warns = new List<string>(tags); warns.Add(recalc);
                        if (tokenLogId > 0) warns.Add("已审核单据经解锁授权修改，修改后需重新审核");
                        else if (env.Enabled) warns.Add("修改后需重新审核");
                        return AttResult.Success(new { idKey = id, needRecalc, auditEnabled = env.Enabled, effective = env.Enabled ? Exc.IsAudited(db, Table, id) : true, conflictTags = tags,
                            warning = Exc.MergeWarnings(warns.ToArray()), message = ClassText(input.FillClass) + "登记已修改" }, recalc, ClassText(input.FillClass) + "登记已修改");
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
                if (old == null) return AttResult.Fail(404, "40401", "补出勤/补加班记录不存在或已被删除");
                long tokenLogId;
                fail = Exc.CheckAuditedWrite(db, env, Table, id, unlockToken, userNo, out tokenLogId);
                if (fail != null) return fail;
                var oldSnap = SnapshotRow(old);
                var pid = Att.Int(old["Person_ID"]); var date = Exc.ParseDateText(Exc.ColumnText(old, "Fill_Date"));
                var lockRes = "KQ.Exception.Person." + pid.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var affected = db.Exec("DELETE FROM dbo.KQ_FillAttend WHERE ID_KEY=@id", SqlSession.P("@id", id));
                        if (affected != 1) throw new InvalidOperationException("补出勤/补加班删除影响行数为 " + affected);
                        Exc.ConsumeUnlockToken(db, tokenLogId, userNo);
                        Exc.WriteLog(db, Table, id, 3, "*", oldSnap, null, 2, userNo, "BS 删除补出勤/补加班");
                        var needRecalc = date.HasValue && Exc.NeedRecalc(db, pid, date.Value);
                        Att.Audit(db, userNo, "exception", "delete", Table, id.ToString(CultureInfo.InvariantCulture), oldSnap, null, "删除补出勤/补加班");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new { idKey = id, deleted = true, needRecalc, warning = Exc.MergeWarnings(recalc, tokenLogId > 0 ? "已审核单据经解锁授权删除" : null), message = "补出勤/补加班记录已删除" }, recalc, "记录已删除");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        /* ==================== 批量 ==================== */

        public static AttResult BatchPreview(AttExtraBatchRequest req, string kqAccount, string userNo)
            => AttendanceExceptionBatchExtra.BatchPreview("fill", req, kqAccount, userNo);

        public static AttResult Batch(AttExtraBatchRequest req, string kqAccount, string userNo)
            => AttendanceExceptionBatchExtra.Batch("fill", req, kqAccount, userNo);
    }
}
