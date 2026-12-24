using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>班次调整：KQ_AdjustClass 单人 CRUD、31 天网格、批量预演/执行（不删除空白单元格既有记录）、显式删除窗口调整。</summary>
    public static class AttendanceExceptionClassAdjust
    {
        private const string Table = Exc.TableAdjustClass;

        private const string BaseSelect = @"
SELECT b.ID_KEY, b.Person_ID, b.Adjust_Date, b.Class_No, b.Remark, b.User_No, b.Update_Date,
       ISNULL(sp.Person_No,'') AS Person_No, ISNULL(sp.Person_Name,'') AS Person_Name, ISNULL(sp.Card_No,'') AS Card_No,
       ISNULL(sp.Dept_ID,0) AS Dept_ID, ISNULL(d.Dept_Name,'') AS Dept_Name, ISNULL(kp.Class_No,'') AS Base_Class_No,
       ISNULL(ci.Class_Name,'') AS Class_Name, ISNULL(ci.Class_Type,'') AS Class_Type,
       CASE WHEN EXISTS(SELECT 1 FROM dbo.BS_KqExceptionLog lg WHERE lg.Bill_Table='KQ_AdjustClass' AND lg.Bill_ID=b.ID_KEY AND lg.Source=2) THEN 'BS' ELSE 'CS' END AS Source
  FROM dbo.KQ_AdjustClass b
  LEFT JOIN dbo.ST_Person sp ON sp.Person_ID=b.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID=sp.Dept_ID
  LEFT JOIN dbo.KQ_Person kp ON kp.Person_ID=b.Person_ID
  LEFT JOIN dbo.V_KQClassInfo ci ON ci.Class_No=b.Class_No";

        private class CellInput
        {
            public int PersonId; public string Date; public string ClassNo; public string ClassName; public string BaseClassNo;
        }

        private class BatchCtx
        {
            public DateTime Start; public string StartText; public string EndText;
            public List<CellInput> Cells; public string RequestHash;
            public List<string> Warnings = new List<string>();
        }

        private static Dictionary<string, object> MapRow(SqlSession db, Dictionary<string, object> r, Exc.AuditEnv env, HashSet<int> audited)
        {
            var id = Att.Int(r["ID_KEY"]);
            var pid = Att.Int(r["Person_ID"]);
            var date = Att.Str(r["Adjust_Date"]);
            var source = Att.Str(r["Source"]);
            var origClassNo = Exc.EffectiveClassNo(db, pid, Att.Str(r["Base_Class_No"]), date, false);
            var origName = origClassNo.Length == 0 ? string.Empty : Exc.ClassName(db, origClassNo);
            var isAudited = env.Enabled && audited.Contains(id);
            return new Dictionary<string, object>
            {
                { "idKey", id }, { "personId", pid }, { "personNo", Att.Str(r["Person_No"]) }, { "personName", Att.Str(r["Person_Name"]) },
                { "cardNo", Att.Str(r["Card_No"]) }, { "deptId", Att.Int(r["Dept_ID"]) }, { "deptName", Att.Str(r["Dept_Name"]) },
                { "adjustDate", date }, { "date", date }, { "classNo", Att.Str(r["Class_No"]) }, { "className", Att.Str(r["Class_Name"]) }, { "classType", Att.Str(r["Class_Type"]) },
                { "originalClassNo", origClassNo }, { "originalClassName", origName },
                { "remark", r["Remark"] == null ? string.Empty : Att.Str(r["Remark"]) }, { "userNo", r["User_No"] == null ? string.Empty : Att.Str(r["User_No"]) },
                { "updateDate", Exc.ApiDateTime(r["Update_Date"]) }, { "source", source }, { "sourceText", Exc.SourceText(source, Table, null, string.Empty) },
                { "audited", isAudited }, { "auditState", env.Enabled ? (isAudited ? 1 : 0) : 0 }, { "auditText", env.Enabled ? (isAudited ? "已审核" : "未审核") : "未启用" },
                { "locked", isAudited }, { "effective", env.Enabled ? isAudited : true },
            };
        }

        private static string SelectWithWhere(string where)
        {
            return BaseSelect + " WHERE " + where + " ORDER BY b.Adjust_Date DESC, b.ID_KEY DESC";
        }

        public static AttResult List(string kqAccount, string userNo, int? deptId, string dateBgn, string dateEnd, string keyword, string classNo, string source, int? auditState, int? personId, int page, int pageSize)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Att.RequireAccount(db, kqAccount, false, out ctx);
                if (fail != null) return fail;
                page = Math.Max(1, page);
                pageSize = Math.Max(1, Math.Min(200, pageSize <= 0 ? 20 : pageSize));
                var env = Exc.LoadAuditEnv(db);
                var scope = Exc.ListScopeDepts(db, userNo, deptId);
                if (scope != null && scope.Count == 0)
                    return AttResult.Success(new { items = new object[0], total = 0, page, pageSize, auditEnabled = env.Enabled, auditDegraded = env.Degraded, auditWarning = env.Warning });
                var raw = db.QueryRows(SelectWithWhere("1=1")).Select(r => MapRow(db, r, env, new HashSet<int>())).ToList();
                var kw = (keyword ?? string.Empty).Trim(); var dBgn = (dateBgn ?? string.Empty).Trim(); var dEnd = (dateEnd ?? string.Empty).Trim(); var cls = (classNo ?? string.Empty).Trim();
                raw = raw.Where(x =>
                    (scope == null || scope.Contains(Convert.ToInt32(x["deptId"]))) &&
                    (personId == null || Convert.ToInt32(x["personId"]) == personId.Value) &&
                    (dBgn.Length == 0 || string.CompareOrdinal(Convert.ToString(x["adjustDate"]), dBgn) >= 0) &&
                    (dEnd.Length == 0 || string.CompareOrdinal(Convert.ToString(x["adjustDate"]), dEnd) <= 0) &&
                    (cls.Length == 0 || string.Equals(Convert.ToString(x["classNo"]), cls, StringComparison.OrdinalIgnoreCase)) &&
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
                // 重新映射以补齐 updateDate 等（已在 MapRow 内完成，无需二次查询）
                return AttResult.Success(new { items = pageRows, total, page, pageSize, auditEnabled = env.Enabled, auditDegraded = env.Degraded, auditWarning = env.Warning }, env.Warning);
            }
        }

        /* ==================== 31 天网格 ==================== */

        public static AttResult Calendar(string kqAccount, string userNo, string startDate, int? deptId, string keyword, int limit)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Att.RequireAccount(db, kqAccount, false, out ctx);
                if (fail != null) return fail;
                DateTime start;
                if (!Att.IsDate((startDate ?? string.Empty).Trim(), out start)) return AttResult.Fail(400, Exc.CodeParam, "起始日期格式应为 yyyy-MM-dd");
                var env = Exc.LoadAuditEnv(db);
                var scope = Exc.ListScopeDepts(db, userNo, deptId);
                if (limit <= 0 || limit > 500) limit = 200;
                var days = new List<object>();
                for (var i = 0; i < 31; i++)
                {
                    var d = start.AddDays(i);
                    days.Add(new { index = i + 1, date = Att.DateText(d), weekday = ((int)d.DayOfWeek == 0 ? 7 : (int)d.DayOfWeek), weekdayText = "周" + "一二三四五六日"[((int)d.DayOfWeek == 0 ? 7 : (int)d.DayOfWeek) - 1], inAccount = Exc.InAccount(ctx, d), inWindow = true });
                }
                var kw = (keyword ?? string.Empty).Trim();
                var persons = db.QueryRows(@"
SELECT sp.Person_ID, sp.Person_No, sp.Person_Name, sp.Dept_ID, ISNULL(d.Dept_Name,'') AS DeptName
  FROM dbo.KQ_Person kp
  JOIN dbo.ST_Person sp ON sp.Person_ID=kp.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID=sp.Dept_ID
 WHERE kp.Person_State=0 ORDER BY sp.Person_No, sp.Person_ID").Select(r => new
                {
                    personId = Att.Int(r["Person_ID"]), personNo = Att.Str(r["Person_No"]), personName = Att.Str(r["Person_Name"]),
                    deptId = Att.Int(r["Dept_ID"]), deptName = Att.Str(r["DeptName"]),
                }).Where(p => (scope == null || scope.Contains(p.deptId)) && (kw.Length == 0 || (p.personNo + " " + p.personName).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
                var totalPersons = persons.Count;
                var picked = persons.Take(limit).ToList();
                var personIds = picked.Select(p => p.personId).ToList();
                var classMap = Exc.LoadClasses(db).ToDictionary(r => Att.Str(r["ClassNo"]), r => new { name = Att.Str(r["ClassName"]), type = Att.Str(r["ClassType"]) }, StringComparer.OrdinalIgnoreCase);
                var cellMap = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                if (personIds.Count > 0)
                {
                    var rows = db.QueryRows("SELECT ID_KEY, Person_ID, Adjust_Date, Class_No FROM dbo.KQ_AdjustClass WHERE Adjust_Date>=@b AND Adjust_Date<=@e AND Person_ID IN (" + string.Join(",", personIds) + ")",
                        SqlSession.P("@b", Att.DateText(start)), SqlSession.P("@e", Att.DateText(start.AddDays(30))));
                    var audited = env.Enabled ? Exc.LoadAuditedIds(db, Table, rows.Select(r => Att.Int(r["ID_KEY"]))) : new HashSet<int>();
                    foreach (var r in rows)
                    {
                        var id = Att.Int(r["ID_KEY"]); var cno = Att.Str(r["Class_No"]);
                        var cname = classMap.ContainsKey(cno) ? classMap[cno].name : string.Empty;
                        cellMap[Att.Int(r["Person_ID"]) + "|" + Att.Str(r["Adjust_Date"])] = new Dictionary<string, object>
                        {
                            { "idKey", id }, { "classNo", cno }, { "className", cname }, { "audited", env.Enabled && audited.Contains(id) },
                        };
                    }
                }
                var resultRows = picked.Select(p =>
                {
                    var cells = new Dictionary<string, object>();
                    foreach (var day in days)
                    {
                        var date = Convert.ToString(day.GetType().GetProperty("date").GetValue(day, null));
                        var key = p.personId + "|" + date;
                        if (cellMap.ContainsKey(key)) cells[date] = cellMap[key];
                    }
                    return new { p.personId, p.personNo, p.personName, p.deptId, p.deptName, cells };
                }).ToList();
                return AttResult.Success(new
                {
                    startDate = Att.DateText(start), endDate = Att.DateText(start.AddDays(30)), window = days, days = 31,
                    classes = classMap.Select(kv => new { classNo = kv.Key, className = kv.Value.name, classType = kv.Value.type, label = "[" + kv.Value.type + "] " + kv.Key + " " + kv.Value.name }).OrderBy(x => x.classType).ThenBy(x => x.classNo).ToList(),
                    persons = resultRows, totalPersons, truncated = totalPersons > picked.Count, @operator = (string)null,
                    auditEnabled = env.Enabled, auditWarning = env.Warning,
                }, env.Warning);
            }
        }

        /* ==================== 单人 CRUD ==================== */

        private static AttResult ValidateSingle(SqlSession db, AttClassAdjustRequest req, AttAccountCtx ctx, string userNo, out int personId, out DateTime date, out string classNo, out string remark)
        {
            personId = req == null ? 0 : req.PersonId; date = DateTime.MinValue; classNo = string.Empty; remark = string.Empty;
            if (req == null) return AttResult.Fail(400, Exc.CodeParam, "请求内容不能为空");
            Exc.PersonCtx person;
            var fail = Exc.ValidatePerson(db, req.PersonId, userNo, out person);
            if (fail != null) return fail;
            fail = Exc.ValidateDate(req.AdjustDate, ctx, "调整日期");
            if (fail != null) return fail;
            date = Exc.ParseDateText(req.AdjustDate).Value;
            classNo = (req.ClassNo ?? string.Empty).Trim();
            if (classNo.Length == 0) return AttResult.Fail(400, Exc.CodeShift, "请选择调整后的班次");
            if (!Exc.ClassExists(db, classNo)) return AttResult.Fail(409, Exc.CodeShift, "班次[" + classNo + "]不存在（需为正常班次或组合班次）");
            remark = (req.Remark ?? string.Empty).Trim();
            if (Att.DbLen(remark) > 100) return AttResult.Fail(400, Exc.CodeParam, "备注长度不能超过 100 字节");
            return null;
        }

        private static string Snapshot(int personId, string date, string classNo, string remark)
        {
            return Exc.Snap("Person_ID", personId, "Adjust_Date", date, "Class_No", classNo, "Remark", remark ?? string.Empty);
        }

        private static int FindDuplicate(SqlSession db, int personId, string date, int? excludeId)
        {
            var sql = "SELECT TOP 1 ID_KEY FROM dbo.KQ_AdjustClass WITH (UPDLOCK, ROWLOCK) WHERE Person_ID=@p AND Adjust_Date=@d" + (excludeId.HasValue ? " AND ID_KEY<>@ex" : "") + " ORDER BY ID_KEY";
            object v = excludeId.HasValue
                ? db.Scalar(sql, SqlSession.P("@p", personId), SqlSession.P("@d", date), SqlSession.P("@ex", excludeId.Value))
                : db.Scalar(sql, SqlSession.P("@p", personId), SqlSession.P("@d", date));
            return v == null ? 0 : Att.Int(v);
        }

        public static AttResult Create(AttClassAdjustRequest req, string kqAccount, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                int pid; DateTime date; string cls, remark;
                fail = ValidateSingle(db, req, ctx, userNo, out pid, out date, out cls, out remark);
                if (fail != null) return fail;
                var ds = Att.DateText(date);
                var lockRes = "KQ.Exception.Person." + pid.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var dup = FindDuplicate(db, pid, ds, null);
                        if (dup > 0) { db.Rollback(); return AttResult.Fail(409, Exc.CodeShift, "该人员当日已有班次调整记录（ID_KEY=" + dup + "），请改为编辑原记录", new { existingId = dup }); }
                        var id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_AdjustClass(Person_ID, Adjust_Date, Class_No, Remark, User_No, Update_Date)
VALUES (@p, @d, @c, @r, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                            SqlSession.P("@p", pid), SqlSession.P("@d", ds), SqlSession.P("@c", cls), SqlSession.P("@r", remark.Length == 0 ? null : remark), SqlSession.P("@u", Att.Cut(userNo, 20))), CultureInfo.InvariantCulture);
                        Exc.WriteLog(db, Table, id, 1, "*", null, Snapshot(pid, ds, cls, remark), 2, userNo, "BS 新增班次调整");
                        var needRecalc = Exc.NeedRecalc(db, pid, date);
                        Att.Audit(db, userNo, "exception", "create", Table, id.ToString(CultureInfo.InvariantCulture), null, Snapshot(pid, ds, cls, remark), "新增班次调整");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new { idKey = id, needRecalc, auditEnabled = env.Enabled, effective = !env.Enabled,
                            warning = Exc.MergeWarnings(recalc, env.Enabled ? "新增单据为未审核状态，审核通过后才参与考勤计算" : null), message = "班次调整已保存" }, recalc, "班次调整已保存");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        public static AttResult Update(int id, AttClassAdjustRequest req, string kqAccount, string userNo, string unlockToken)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                var old = Exc.LoadBillRow(db, Table, id);
                if (old == null) return AttResult.Fail(404, "40401", "班次调整记录不存在或已被删除");
                long tokenLogId;
                fail = Exc.CheckAuditedWrite(db, env, Table, id, unlockToken, userNo, out tokenLogId);
                if (fail != null) return fail;
                int pid; DateTime date; string cls, remark;
                fail = ValidateSingle(db, req, ctx, userNo, out pid, out date, out cls, out remark);
                if (fail != null) return fail;
                var ds = Att.DateText(date);
                var oldSnap = Snapshot(Att.Int(old["Person_ID"]), Exc.ColumnText(old, "Adjust_Date"), Exc.ColumnText(old, "Class_No"), Exc.ColumnText(old, "Remark"));
                var newSnap = Snapshot(pid, ds, cls, remark);
                var lockRes = "KQ.Exception.Person." + pid.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var dup = FindDuplicate(db, pid, ds, id);
                        if (dup > 0 && dup != id) { db.Rollback(); return AttResult.Fail(409, Exc.CodeShift, "该人员当日已有班次调整记录（ID_KEY=" + dup + "），请改为编辑原记录", new { existingId = dup }); }
                        var affected = db.Exec("UPDATE dbo.KQ_AdjustClass SET Person_ID=@p, Adjust_Date=@d, Class_No=@c, Remark=@r, User_No=@u, Update_Date=GETDATE() WHERE ID_KEY=@id",
                            SqlSession.P("@p", pid), SqlSession.P("@d", ds), SqlSession.P("@c", cls), SqlSession.P("@r", remark.Length == 0 ? null : remark),
                            SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@id", id));
                        if (affected != 1) throw new InvalidOperationException("班次调整修改影响行数为 " + affected);
                        Exc.ConsumeUnlockToken(db, tokenLogId, userNo);
                        Exc.WriteLog(db, Table, id, 2, "PersonId,AdjustDate,ClassNo,Remark", oldSnap, newSnap, 2, userNo, "BS 修改班次调整" + (tokenLogId > 0 ? "（已审核单据已解锁授权）" : string.Empty));
                        var needRecalc = Exc.NeedRecalc(db, pid, date);
                        Att.Audit(db, userNo, "exception", "update", Table, id.ToString(CultureInfo.InvariantCulture), oldSnap, newSnap, "修改班次调整");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new { idKey = id, needRecalc, auditEnabled = env.Enabled, effective = env.Enabled ? Exc.IsAudited(db, Table, id) : true,
                            warning = Exc.MergeWarnings(recalc, tokenLogId > 0 ? "已审核单据经解锁授权修改，修改后需重新审核" : (env.Enabled ? "修改后需重新审核" : null)), message = "班次调整已修改" }, recalc, "班次调整已修改");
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
                if (old == null) return AttResult.Fail(404, "40401", "班次调整记录不存在或已被删除");
                long tokenLogId;
                fail = Exc.CheckAuditedWrite(db, env, Table, id, unlockToken, userNo, out tokenLogId);
                if (fail != null) return fail;
                var pid = Att.Int(old["Person_ID"]); var ds = Exc.ColumnText(old, "Adjust_Date");
                var oldSnap = Snapshot(pid, ds, Exc.ColumnText(old, "Class_No"), Exc.ColumnText(old, "Remark"));
                var date = Exc.ParseDateText(ds);
                var lockRes = "KQ.Exception.Person." + pid.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var affected = db.Exec("DELETE FROM dbo.KQ_AdjustClass WHERE ID_KEY=@id", SqlSession.P("@id", id));
                        if (affected != 1) throw new InvalidOperationException("班次调整删除影响行数为 " + affected);
                        Exc.ConsumeUnlockToken(db, tokenLogId, userNo);
                        Exc.WriteLog(db, Table, id, 3, "*", oldSnap, null, 2, userNo, "BS 删除班次调整");
                        var needRecalc = date.HasValue && Exc.NeedRecalc(db, pid, date.Value);
                        Att.Audit(db, userNo, "exception", "delete", Table, id.ToString(CultureInfo.InvariantCulture), oldSnap, null, "删除班次调整");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new { idKey = id, deleted = true, needRecalc, warning = Exc.MergeWarnings(recalc, tokenLogId > 0 ? "已审核单据经解锁授权删除" : null), message = "班次调整已删除" }, recalc, "班次调整已删除");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        /* ==================== 批量预演 / 执行 ==================== */

        private static AttResult BuildBatch(SqlSession db, AttClassAdjustBatchRequest req, AttAccountCtx ctx, string userNo, out BatchCtx bctx)
        {
            bctx = new BatchCtx();
            if (req == null) return AttResult.Fail(400, Exc.CodeParam, "请求内容不能为空");
            DateTime start;
            if (!Att.IsDate((req.StartDate ?? string.Empty).Trim(), out start)) return AttResult.Fail(400, Exc.CodeParam, "起始日期格式应为 yyyy-MM-dd");
            var end = start.AddDays(30);
            bctx.Start = start; bctx.StartText = Att.DateText(start); bctx.EndText = Att.DateText(end);
            var rawCells = (req.Cells ?? new List<AttClassAdjustCell>()).Where(c => c != null && !string.IsNullOrWhiteSpace(c.ClassNo)).ToList();
            if (rawCells.Count == 0) return AttResult.Fail(400, Exc.CodeBatchParam, "网格中没有可保存的调整（空白单元格表示不调整，不会删除既有调整）");
            if (rawCells.Count > 5000) return AttResult.Fail(400, Exc.CodeBatchParam, "单次批量班次调整最多 5000 个单元格，请缩小人员范围");
            bool unrestricted;
            var allowed = Att.AllowedDeptIds(db, userNo, out unrestricted);
            var personCache = new Dictionary<int, Exc.PersonCtx>();
            var classCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cells = new List<CellInput>();
            foreach (var c in rawCells)
            {
                DateTime d;
                if (!Att.IsDate((c.Date ?? string.Empty).Trim(), out d)) return AttResult.Fail(400, Exc.CodeBatchParam, "单元格日期格式应为 yyyy-MM-dd");
                if (d < start || d > end) return AttResult.Fail(400, Exc.CodeBatchParam, "单元格日期[" + Att.DateText(d) + "]不在起始日 " + bctx.StartText + " 起的 31 天窗口内");
                if (!Exc.InAccount(ctx, d)) return AttResult.Fail(409, Exc.CodeDate, "单元格日期[" + Att.DateText(d) + "]不在当前账套区间内，不可调整");
                Exc.PersonCtx p;
                if (!personCache.TryGetValue(c.PersonId, out p)) { p = Exc.LoadPerson(db, c.PersonId); personCache[c.PersonId] = p; }
                if (p == null || !p.Active) return AttResult.Fail(409, Att.CodePerson, "人员[" + c.PersonId + "]不存在或已停用，不能批量调整班次");
                if (!unrestricted && !allowed.Contains(p.DeptId)) return AttResult.Fail(403, Att.CodeOutOfScope, "人员[" + p.PersonName + "]不在您的部门数据范围内");
                var cno = (c.ClassNo ?? string.Empty).Trim();
                if (!classCache.ContainsKey(cno))
                {
                    if (!Exc.ClassExists(db, cno)) return AttResult.Fail(409, Exc.CodeShift, "班次[" + cno + "]不存在（需为正常班次或组合班次）");
                    classCache[cno] = Exc.ClassName(db, cno);
                }
                var key = c.PersonId + "|" + Att.DateText(d);
                if (!keys.Add(key)) return AttResult.Fail(400, Exc.CodeBatchParam, "人员[" + p.PersonName + "]日期[" + Att.DateText(d) + "]在网格中重复提交");
                cells.Add(new CellInput { PersonId = c.PersonId, Date = Att.DateText(d), ClassNo = cno, ClassName = classCache[cno], BaseClassNo = p.ClassNo });
            }
            bctx.Cells = cells;
            var raw = "adjust|" + bctx.StartText + "|" + string.Join(",", cells.OrderBy(c => c.PersonId).ThenBy(c => c.Date, StringComparer.Ordinal).Select(c => c.PersonId + "|" + c.Date + "|" + c.ClassNo));
            using (var sha = SHA256.Create()) bctx.RequestHash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(raw))).Replace("-", string.Empty).ToLowerInvariant();
            return null;
        }

        private class PreviewInfo
        {
            public int Added, Updated, Unchanged, SkippedAudited, WindowExisting;
            public List<Dictionary<string, object>> Items;
        }

        private static PreviewInfo Evaluate(SqlSession db, BatchCtx bctx, Exc.AuditEnv env, bool lockRows, bool apply)
        {
            var info = new PreviewInfo { Items = new List<Dictionary<string, object>>() };
            var personIds = bctx.Cells.Select(c => c.PersonId).Distinct().ToList();
            var windowExisting = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_AdjustClass WHERE Adjust_Date>=@b AND Adjust_Date<=@e AND Person_ID IN (" + string.Join(",", personIds) + ")",
                SqlSession.P("@b", bctx.StartText), SqlSession.P("@e", bctx.EndText));
            info.WindowExisting = windowExisting;
            foreach (var c in bctx.Cells)
            {
                var existing = db.QuerySingleRow("SELECT ID_KEY, Class_No, Remark FROM dbo.KQ_AdjustClass" + (lockRows ? " WITH (UPDLOCK, ROWLOCK)" : string.Empty) + " WHERE Person_ID=@p AND Adjust_Date=@d",
                    SqlSession.P("@p", c.PersonId), SqlSession.P("@d", c.Date));
                if (existing == null)
                {
                    info.Added++;
                    if (apply)
                    {
                        var id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_AdjustClass(Person_ID, Adjust_Date, Class_No, Remark, User_No, Update_Date)
VALUES (@p, @d, @c, @rm, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                            SqlSession.P("@p", c.PersonId), SqlSession.P("@d", c.Date), SqlSession.P("@c", c.ClassNo), SqlSession.P("@rm", "批量调整"), SqlSession.P("@u", Att.Cut(CurrentBatchOperator, 20))), CultureInfo.InvariantCulture);
                    }
                    info.Items.Add(new Dictionary<string, object> { { "personId", c.PersonId }, { "workDate", c.Date }, { "classNo", c.ClassNo }, { "action", "insert" }, { "result", 0 }, { "message", "新增" } });
                }
                else
                {
                    var exId = Att.Int(existing["ID_KEY"]); var exCls = Att.Str(existing["Class_No"]);
                    if (string.Equals(exCls, c.ClassNo, StringComparison.OrdinalIgnoreCase))
                    {
                        info.Unchanged++;
                        info.Items.Add(new Dictionary<string, object> { { "personId", c.PersonId }, { "workDate", c.Date }, { "classNo", c.ClassNo }, { "idKey", exId }, { "action", "unchanged" }, { "result", 1 }, { "message", "班次相同，无需修改" } });
                    }
                    else if (env.Enabled && Exc.IsAudited(db, Table, exId))
                    {
                        info.SkippedAudited++;
                        info.Items.Add(new Dictionary<string, object> { { "personId", c.PersonId }, { "workDate", c.Date }, { "classNo", c.ClassNo }, { "idKey", exId }, { "action", "skippedAudited" }, { "result", 1 }, { "message", "已审核跳过" } });
                    }
                    else
                    {
                        info.Updated++;
                        if (apply)
                        {
                            var oldSnap = Snapshot(c.PersonId, c.Date, exCls, Exc.ColumnText(existing, "Remark"));
                            var affected = db.Exec("UPDATE dbo.KQ_AdjustClass SET Class_No=@c, Remark=@rm, User_No=@u, Update_Date=GETDATE() WHERE ID_KEY=@id",
                                SqlSession.P("@c", c.ClassNo), SqlSession.P("@rm", "批量调整"), SqlSession.P("@u", Att.Cut(CurrentBatchOperator, 20)), SqlSession.P("@id", exId));
                            if (affected != 1) throw new InvalidOperationException("班次调整批量修改影响行数为 " + affected);
                            Exc.WriteLog(db, Table, exId, 2, "ClassNo,Remark", oldSnap, Snapshot(c.PersonId, c.Date, c.ClassNo, "批量调整"), 2, CurrentBatchOperator, "BS 批量班次调整");
                        }
                        info.Items.Add(new Dictionary<string, object> { { "personId", c.PersonId }, { "workDate", c.Date }, { "classNo", c.ClassNo }, { "idKey", exId }, { "action", "update" }, { "result", 0 }, { "message", "修改" } });
                    }
                }
            }
            return info;
        }

        [ThreadStatic]
        private static string _batchOperator;
        private static string CurrentBatchOperator { get { return _batchOperator ?? string.Empty; } set { _batchOperator = value; } }

        public static AttResult BatchPreview(AttClassAdjustBatchRequest req, string kqAccount, string userNo)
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
                var info = Evaluate(db, bctx, env, false, false);
                var writeFail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                var limit = Math.Max(1, Att.ConfigInt(db, "Kq.Exception.BatchSyncLimit", 100));
                return AttResult.Success(new
                {
                    startDate = bctx.StartText, endDate = bctx.EndText, totalCells = bctx.Cells.Count,
                    added = info.Added, updated = info.Updated, unchanged = info.Unchanged, skippedAudited = info.SkippedAudited,
                    windowExisting = info.WindowExisting, unaffected = info.WindowExisting - info.Updated - info.SkippedAudited,
                    requestHash = bctx.RequestHash, writable = writeFail == null, noWriteReason = writeFail == null ? null : writeFail.Message,
                    estimatedAsync = bctx.Cells.Count > limit,
                    message = "将新增 " + info.Added + " 条、修改 " + info.Updated + " 条、已审核跳过 " + info.SkippedAudited + " 条、相同无需修改 " + info.Unchanged + " 条；窗口内已有 " + info.WindowExisting + " 条调整，其中 " + (info.WindowExisting - info.Updated - info.SkippedAudited) + " 条不受影响；清空单元格不会删除已有调整",
                });
            }
        }

        public static AttResult Batch(AttClassAdjustBatchRequest req, string kqAccount, string userNo)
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
                var limit = Math.Max(1, Att.ConfigInt(db, "Kq.Exception.BatchSyncLimit", 100));
                var async = bctx.Cells.Count > limit;
                var lockRes = "KQ.Exception.Batch." + ctx.AccountCode;
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "当前账套有其他批量登记作业正在保存，请稍后重试");
                CurrentBatchOperator = userNo;
                try
                {
                    if (async)
                    {
                        db.Begin();
                        try
                        {
                            var jobId = AttendanceExceptionJobs.CreateJob(db, 2, ctx.AccountCode, bctx.StartText, bctx.EndText, null, null,
                                Exc.PackParams("op", userNo, "rm", "批量调整"), bctx.Cells.Count, userNo, "排队中", 0);
                            var pendingItems = bctx.Cells.Select(c => new AttendanceExceptionJobs.JobItem
                            {
                                PersonId = c.PersonId, Date = c.Date, Message = "PENDING|" + c.ClassNo, Result = 3,
                            }).ToList();
                            AttendanceExceptionJobs.AddItems(db, jobId, pendingItems);
                            Att.Audit(db, userNo, "exception", "batch-adjust", "BS_KqBatchJob", jobId.ToString(CultureInfo.InvariantCulture), null, "cells=" + bctx.Cells.Count, "批量班次调整转异步作业");
                            db.Commit();
                            return AttResult.Success(new
                            {
                                jobId, async = true, status = 0, statusText = AttendanceExceptionJobs.JobStatusText(0), total = bctx.Cells.Count, added = 0, updated = 0, skippedAudited = 0, unchanged = 0,
                                requestHash = bctx.RequestHash, needRecalc = false,
                                warning = "单元格数超过 " + limit + " 个，已转后台作业分片执行；清空单元格不会删除既有调整，如需撤销请使用“删除窗口调整”",
                                message = "批量班次调整已提交后台作业",
                            });
                        }
                        catch { db.Rollback(); throw; }
                    }

                    db.Begin();
                    try
                    {
                        var info = Evaluate(db, bctx, env, true, true);
                        var jobId = AttendanceExceptionJobs.CreateJob(db, 2, ctx.AccountCode, bctx.StartText, bctx.EndText, null, null,
                            Exc.PackParams("op", userNo, "rm", "批量调整"), bctx.Cells.Count, userNo, "批量班次调整同步执行", 1);
                        var resultItems = info.Items.Select(it => new AttendanceExceptionJobs.JobItem
                        {
                            PersonId = Convert.ToInt32(it["personId"]),
                            Date = Convert.ToString(it["workDate"]),
                            Message = Convert.ToString(it["message"]),
                            Result = Convert.ToInt32(it["result"]),
                            TargetId = it.ContainsKey("idKey") ? Convert.ToInt32(it["idKey"]) : 0,
                        }).ToList();
                        AttendanceExceptionJobs.AddItems(db, jobId, resultItems);
                        var msg = "批量班次调整完成：新增 " + info.Added + " 条、修改 " + info.Updated + " 条、已审核跳过 " + info.SkippedAudited + " 条、相同 " + info.Unchanged + " 条；窗口内已有 " + info.WindowExisting + " 条调整，清空单元格不会删除既有调整";
                        AttendanceExceptionJobs.RefreshCounts(db, jobId, msg);
                        var needRecalc = (info.Added + info.Updated) > 0 && Exc.NeedRecalc(db, bctx.Cells[0].PersonId, bctx.Start);
                        Att.Audit(db, userNo, "exception", "batch-adjust", Table, jobId.ToString(CultureInfo.InvariantCulture), null, "added=" + info.Added + " updated=" + info.Updated + " skippedAudited=" + info.SkippedAudited, msg);
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new
                        {
                            jobId, async = false, status = 2, statusText = AttendanceExceptionJobs.JobStatusText(2),
                            total = bctx.Cells.Count, added = info.Added, updated = info.Updated, skippedAudited = info.SkippedAudited, unchanged = info.Unchanged,
                            windowExisting = info.WindowExisting, unaffected = info.WindowExisting - info.Updated - info.SkippedAudited,
                            requestHash = bctx.RequestHash, needRecalc, warning = Exc.MergeWarnings(recalc), message = msg,
                        }, recalc, "批量班次调整完成");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); CurrentBatchOperator = userNo; }
            }
        }

        public static AttResult BatchDelete(AttClassBatchDeleteRequest req, string kqAccount, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                if (req == null) return AttResult.Fail(400, Exc.CodeParam, "请求内容不能为空");
                DateTime start;
                if (!Att.IsDate((req.StartDate ?? string.Empty).Trim(), out start)) return AttResult.Fail(400, Exc.CodeParam, "起始日期格式应为 yyyy-MM-dd");
                var ids = (req.PersonIds ?? new List<int>()).Where(i => i > 0).Distinct().ToList();
                if (ids.Count == 0) return AttResult.Fail(400, Exc.CodeBatchParam, "请选择需要删除窗口调整的人员");
                if (!req.Confirm) return AttResult.Fail(400, Exc.CodeConfirm, "删除窗口调整将删除所选人员在 31 天窗口内的未审核调整记录，请二次确认后执行", new { requiresConfirm = true });
                var env = Exc.LoadAuditEnv(db);
                var b = Att.DateText(start); var e = Att.DateText(start.AddDays(30));
                var lockRes = "KQ.Exception.Batch." + ctx.AccountCode;
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "当前账套有其他批量登记作业正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var rows = db.QueryRows("SELECT ID_KEY, Person_ID, Adjust_Date, Class_No, Remark FROM dbo.KQ_AdjustClass WITH (UPDLOCK, ROWLOCK) WHERE Adjust_Date>=@b AND Adjust_Date<=@e AND Person_ID IN (" + string.Join(",", ids) + ") ORDER BY Person_ID, Adjust_Date",
                            SqlSession.P("@b", b), SqlSession.P("@e", e));
                        var auditedIds = env.Enabled ? Exc.LoadAuditedIds(db, Table, rows.Select(r => Att.Int(r["ID_KEY"]))) : new HashSet<int>();
                        var items = new List<object>(); var deleted = 0; var skippedAudited = 0;
                        foreach (var r in rows)
                        {
                            var id = Att.Int(r["ID_KEY"]); var pid = Att.Int(r["Person_ID"]); var date = Att.Str(r["Adjust_Date"]); var cls = Att.Str(r["Class_No"]);
                            if (auditedIds.Contains(id))
                            {
                                skippedAudited++;
                                items.Add(new { idKey = id, personId = pid, workDate = date, classNo = cls, result = 1, resultText = "已审核跳过", message = "已审核单据不可删除" });
                                continue;
                            }
                            var oldSnap = Snapshot(pid, date, cls, Exc.ColumnText(r, "Remark"));
                            var affected = db.Exec("DELETE FROM dbo.KQ_AdjustClass WHERE ID_KEY=@id", SqlSession.P("@id", id));
                            if (affected != 1) throw new InvalidOperationException("删除窗口调整影响行数为 " + affected);
                            Exc.WriteLog(db, Table, id, 3, "*", oldSnap, null, 2, userNo, "BS 删除窗口调整（窗口 " + b + "~" + e + "）");
                            deleted++;
                            items.Add(new { idKey = id, personId = pid, workDate = date, classNo = cls, result = 0, resultText = "已删除", message = "已删除" });
                        }
                        Att.Audit(db, userNo, "exception", "batch-delete-adjust", Table, b + "~" + e, null, "deleted=" + deleted + " skippedAudited=" + skippedAudited, "删除 31 天窗口内班次调整");
                        db.Commit();
                        return AttResult.Success(new
                        {
                            windowBgn = b, windowEnd = e, total = rows.Count, deleted, skippedAudited, items,
                            warning = skippedAudited > 0 ? "有 " + skippedAudited + " 条已审核调整被跳过，未删除" : null,
                            message = "已删除 " + deleted + " 条窗口内调整" + (skippedAudited > 0 ? "，跳过已审核 " + skippedAudited + " 条" : string.Empty),
                        }, skippedAudited > 0 ? "有 " + skippedAudited + " 条已审核调整被跳过，未删除" : null, "删除窗口调整完成");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        /* ==================== 后台作业条目（一人一日，Message 内携带目标班次） ==================== */

        public static void ExecuteJobItem(SqlSession db, Dictionary<string, string> param, long jobId, int personId, string workDate, string payload, string operatorNo, out int result, out string message)
        {
            var raw = payload ?? string.Empty;
            var idx = raw.IndexOf('|');
            var classNo = idx >= 0 ? raw.Substring(idx + 1).Trim() : raw.Trim();
            if (classNo.Length == 0 || !Exc.ClassExists(db, classNo)) { result = 2; message = "目标班次[" + classNo + "]不存在"; return; }
            string remark; if (!param.TryGetValue("rm", out remark) || string.IsNullOrEmpty(remark)) remark = "批量调整";
            var existing = db.QuerySingleRow("SELECT ID_KEY, Class_No, Remark FROM dbo.KQ_AdjustClass WITH (UPDLOCK, ROWLOCK) WHERE Person_ID=@p AND Adjust_Date=@d",
                SqlSession.P("@p", personId), SqlSession.P("@d", workDate));
            if (existing == null)
            {
                var id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_AdjustClass(Person_ID, Adjust_Date, Class_No, Remark, User_No, Update_Date)
VALUES (@p, @d, @c, @rm, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                    SqlSession.P("@p", personId), SqlSession.P("@d", workDate), SqlSession.P("@c", classNo), SqlSession.P("@rm", remark), SqlSession.P("@u", Att.Cut(operatorNo, 20))), CultureInfo.InvariantCulture);
                Exc.WriteLog(db, Table, id, 1, "*", null, Snapshot(personId, workDate, classNo, remark), 2, operatorNo, "批量班次调整后台作业#" + jobId.ToString(CultureInfo.InvariantCulture));
                result = 0; message = "新增"; return;
            }
            var exId = Att.Int(existing["ID_KEY"]); var exCls = Att.Str(existing["Class_No"]);
            if (string.Equals(exCls, classNo, StringComparison.OrdinalIgnoreCase)) { result = 1; message = "班次相同，无需修改"; return; }
            var env = Exc.LoadAuditEnv(db);
            if (env.Enabled && Exc.IsAudited(db, Table, exId)) { result = 1; message = "已审核跳过"; return; }
            var oldSnap = Snapshot(personId, workDate, exCls, Exc.ColumnText(existing, "Remark"));
            var affected = db.Exec("UPDATE dbo.KQ_AdjustClass SET Class_No=@c, Remark=@rm, User_No=@u, Update_Date=GETDATE() WHERE ID_KEY=@id",
                SqlSession.P("@c", classNo), SqlSession.P("@rm", remark), SqlSession.P("@u", Att.Cut(operatorNo, 20)), SqlSession.P("@id", exId));
            if (affected != 1) throw new InvalidOperationException("班次调整批量修改影响行数为 " + affected);
            Exc.WriteLog(db, Table, exId, 2, "ClassNo,Remark", oldSnap, Snapshot(personId, workDate, classNo, remark), 2, operatorNo, "批量班次调整后台作业#" + jobId.ToString(CultureInfo.InvariantCulture));
            result = 0; message = "修改";
        }
    }
}
