using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>增补刷卡：KQ_SupplyTime 单人 CRUD、真实刷卡/微信待审批对照与强制保存、待审批申请计数、微信来源反查。</summary>
    public static class AttendanceExceptionSupply
    {
        private const string Table = Exc.TableSupply;

        private const string BaseSelect = @"
SELECT b.ID_KEY, b.Person_ID, b.Supply_Date, b.Supply_Time, b.Supply_Reason, b.Supply_Class, b.Remark, b.User_No, b.Update_Date,
       ISNULL(sp.Person_No,'') AS Person_No, ISNULL(sp.Person_Name,'') AS Person_Name, ISNULL(sp.Card_No,'') AS Card_No,
       ISNULL(sp.Dept_ID,0) AS Dept_ID, ISNULL(d.Dept_Name,'') AS Dept_Name,
       CASE WHEN LTRIM(RTRIM(ISNULL(b.User_No,'')))='WECHAT' THEN 'WECHAT'
            WHEN EXISTS(SELECT 1 FROM dbo.BS_KqExceptionLog lg WHERE lg.Bill_Table='KQ_SupplyTime' AND lg.Bill_ID=b.ID_KEY AND lg.Source=2) THEN 'BS'
            ELSE 'CS' END AS Source
  FROM dbo.KQ_SupplyTime b
  LEFT JOIN dbo.ST_Person sp ON sp.Person_ID=b.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID=sp.Dept_ID";

        private class SupplyInput
        {
            public int PersonId; public DateTime Date; public string DateText; public string Time; public int SupplyClass; public string SupplyReason; public string Remark;
        }

        public static string ClassText(int cls)
        {
            switch (cls) { case 1: return "只用进"; case 2: return "只用出"; default: return "进/出"; }
        }

        private static bool NormalizeTime(string raw, out string normalized)
        {
            normalized = null;
            var s = (raw ?? string.Empty).Trim();
            if (s.Length == 0) return false;
            var m = Regex.Match(s, @"^([01]?\d|2[0-3]):([0-5]\d)$");
            if (!m.Success) return false;
            normalized = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture).ToString("00", CultureInfo.InvariantCulture) + ":" + m.Groups[2].Value;
            return true;
        }

        private static int TimeMinutes(string hhmm)
        {
            if (string.IsNullOrEmpty(hhmm) || hhmm.Length != 5 || hhmm[2] != ':') return -1;
            int h, m;
            if (!int.TryParse(hhmm.Substring(0, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out h)) return -1;
            if (!int.TryParse(hhmm.Substring(3, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out m)) return -1;
            return h * 60 + m;
        }

        private static Dictionary<string, object> MapRow(SqlSession db, AttAccountCtx ctx, Dictionary<string, object> r, Exc.AuditEnv env, HashSet<int> audited, Dictionary<int, Dictionary<string, object>> applies)
        {
            var id = Att.Int(r["ID_KEY"]); var source = Att.Str(r["Source"]); var cls = Att.Int(r["Supply_Class"]); var date = Att.Str(r["Supply_Date"]);
            Dictionary<string, object> apply = null;
            if (source == "WECHAT") applies.TryGetValue(id, out apply);
            var remark = r["Remark"] == null ? string.Empty : Att.Str(r["Remark"]);
            var isAudited = env.Enabled && audited.Contains(id);
            var beforeAccount = ctx != null && !string.IsNullOrEmpty(ctx.DateBgn) && string.CompareOrdinal(date, ctx.DateBgn) < 0;
            return new Dictionary<string, object>
            {
                { "idKey", id }, { "personId", Att.Int(r["Person_ID"]) }, { "personNo", Att.Str(r["Person_No"]) }, { "personName", Att.Str(r["Person_Name"]) },
                { "cardNo", Att.Str(r["Card_No"]) }, { "deptId", Att.Int(r["Dept_ID"]) }, { "deptName", Att.Str(r["Dept_Name"]) },
                { "supplyDate", date }, { "date", date }, { "supplyTime", Att.Str(r["Supply_Time"]) }, { "supplyClass", cls }, { "supplyClassText", ClassText(cls) },
                { "supplyReason", r["Supply_Reason"] == null ? string.Empty : Att.Str(r["Supply_Reason"]) },
                { "remark", remark }, { "userNo", r["User_No"] == null ? string.Empty : Att.Str(r["User_No"]) }, { "updateDate", Exc.ApiDateTime(r["Update_Date"]) },
                { "source", source }, { "sourceText", Exc.SourceText(source, Table, apply, remark) }, { "sourceApply", apply }, { "beforeAccountDate", beforeAccount },
                { "audited", isAudited }, { "auditState", env.Enabled ? (isAudited ? 1 : 0) : 0 }, { "auditText", env.Enabled ? (isAudited ? "已审核" : "未审核") : "未启用" },
                { "locked", isAudited }, { "effective", env.Enabled ? isAudited : true },
            };
        }

        public static AttResult List(string kqAccount, string userNo, int? deptId, string dateBgn, string dateEnd, string keyword, int? supplyClass, string source, int? auditState, int? personId, int page, int pageSize)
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
                var applies = Exc.LoadSourceApplies(db, Table);
                var raw = db.QueryRows(BaseSelect + " ORDER BY b.Supply_Date DESC, b.Supply_Time DESC, b.ID_KEY DESC").Select(r => MapRow(db, ctx, r, env, new HashSet<int>(), applies)).ToList();
                var kw = (keyword ?? string.Empty).Trim(); var dBgn = (dateBgn ?? string.Empty).Trim(); var dEnd = (dateEnd ?? string.Empty).Trim();
                raw = raw.Where(x =>
                    (scope == null || scope.Contains(Convert.ToInt32(x["deptId"]))) &&
                    (personId == null || Convert.ToInt32(x["personId"]) == personId.Value) &&
                    (dBgn.Length == 0 || string.CompareOrdinal(Convert.ToString(x["supplyDate"]), dBgn) >= 0) &&
                    (dEnd.Length == 0 || string.CompareOrdinal(Convert.ToString(x["supplyDate"]), dEnd) <= 0) &&
                    (supplyClass == null || Convert.ToInt32(x["supplyClass"]) == supplyClass.Value) &&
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

        public static AttResult Get(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var env = Exc.LoadAuditEnv(db);
                var r = db.QuerySingleRow(BaseSelect + " WHERE b.ID_KEY=@id", SqlSession.P("@id", id));
                if (r == null) return AttResult.Fail(404, "40401", "补卡记录不存在或已被删除");
                var applies = Exc.LoadSourceApplies(db, Table);
                var audited = env.Enabled ? Exc.LoadAuditedIds(db, Table, new[] { id }) : new HashSet<int>();
                var dto = MapRow(db, null, r, env, audited, applies);
                dto["dayBrushCards"] = AttendanceExceptionMeta.LoadBrushTokens(db, Convert.ToInt32(dto["personId"]), Convert.ToString(dto["supplyDate"]));
                return AttResult.Success(dto, env.Warning);
            }
        }

        public static AttResult PendingApplies()
        {
            using (var db = SqlAccess.Open())
            {
                var rows = db.QueryRows(@"SELECT Apply_No, Apply_Type, Person_ID, Person_No, Person_Name, Supply_Date, Supply_Time, Supply_Class, Appeal_Date, Appeal_Time, Appeal_Type, Reason, Create_Time
  FROM dbo.WX_KQ_Apply WHERE Status=0 AND Apply_Type IN ('resign','appeal') ORDER BY Create_Time DESC, ID_KEY DESC");
                var items = rows.Select(r => new
                {
                    applyNo = Att.Str(r["Apply_No"]), applyType = Att.Str(r["Apply_Type"]), applyTypeText = Exc.ApplyTypeText(Att.Str(r["Apply_Type"])),
                    personId = Att.Int(r["Person_ID"]), personNo = Att.Str(r["Person_No"]), personName = Att.Str(r["Person_Name"]),
                    supplyDate = Att.Str(r["Supply_Date"]), supplyTime = Att.Str(r["Supply_Time"]), supplyClass = Att.Int(r["Supply_Class"]),
                    appealDate = Att.Str(r["Appeal_Date"]), appealTime = Att.Str(r["Appeal_Time"]), appealType = Att.Str(r["Appeal_Type"]),
                    reason = Att.Str(r["Reason"]), createTime = Exc.ApiDateTime(r["Create_Time"]), dateRange = Exc.ApplyDateRange(r),
                }).ToList();
                return AttResult.Success(new { count = items.Count, items }, items.Count > 0 ? "有 " + items.Count + " 条补签/申诉申请待审批，点击可查看并审批" : null);
            }
        }

        /* ==================== 校验与冲突 ==================== */

        private static AttResult Validate(SqlSession db, AttSupplyRequest req, AttAccountCtx ctx, string userNo, out SupplyInput input, out Exc.PersonCtx person)
        {
            input = new SupplyInput(); person = null;
            if (req == null) return AttResult.Fail(400, Exc.CodeParam, "请求内容不能为空");
            var fail = Exc.ValidatePerson(db, req.PersonId, userNo, out person);
            if (fail != null) return fail;
            fail = Exc.ValidateDate(req.SupplyDate, ctx, "补卡日期", true);
            if (fail != null) return fail;
            input.PersonId = req.PersonId; input.Date = Exc.ParseDateText(req.SupplyDate).Value; input.DateText = Att.DateText(input.Date);
            string time;
            if (!NormalizeTime(req.SupplyTime, out time))
                return AttResult.Fail(400, Exc.CodeParam, "补卡时刻必填，格式应为 HH:mm（00:00–23:59，不含秒）");
            input.Time = time;
            if (!req.SupplyClass.HasValue || req.SupplyClass.Value < 0 || req.SupplyClass.Value > 2)
                return AttResult.Fail(400, Exc.CodeParam, "补卡类别只能为 0（进/出）、1（只用进）或 2（只用出）");
            input.SupplyClass = req.SupplyClass.Value;
            input.SupplyReason = (req.SupplyReason ?? string.Empty).Trim();
            if (Att.DbLen(input.SupplyReason) > 40) return AttResult.Fail(400, Exc.CodeParam, "补卡原因长度不能超过 40 字节");
            input.Remark = (req.Remark ?? string.Empty).Trim();
            if (Att.DbLen(input.Remark) > 100) return AttResult.Fail(400, Exc.CodeParam, "备注长度不能超过 100 字节");
            return null;
        }

        private static string Snapshot(SupplyInput x)
        {
            return Exc.Snap("Person_ID", x.PersonId, "Supply_Date", x.DateText, "Supply_Time", x.Time, "Supply_Class", x.SupplyClass, "Supply_Reason", x.SupplyReason, "Remark", x.Remark);
        }

        private static string SnapshotRow(Dictionary<string, object> r)
        {
            return Exc.Snap("Person_ID", Att.Int(r["Person_ID"]), "Supply_Date", Exc.ColumnText(r, "Supply_Date"), "Supply_Time", Exc.ColumnText(r, "Supply_Time"),
                "Supply_Class", Att.Int(r["Supply_Class"]), "Supply_Reason", Exc.ColumnText(r, "Supply_Reason"), "Remark", Exc.ColumnText(r, "Remark"));
        }

        private static int FindDuplicate(SqlSession db, SupplyInput x, int? excludeId)
        {
            var sql = "SELECT TOP 1 ID_KEY FROM dbo.KQ_SupplyTime WITH (UPDLOCK, ROWLOCK) WHERE Person_ID=@p AND Supply_Date=@d AND Supply_Time=@t" + (excludeId.HasValue ? " AND ID_KEY<>@ex" : "") + " ORDER BY ID_KEY";
            object v = excludeId.HasValue
                ? db.Scalar(sql, SqlSession.P("@p", x.PersonId), SqlSession.P("@d", x.DateText), SqlSession.P("@t", x.Time), SqlSession.P("@ex", excludeId.Value))
                : db.Scalar(sql, SqlSession.P("@p", x.PersonId), SqlSession.P("@d", x.DateText), SqlSession.P("@t", x.Time));
            return v == null ? 0 : Att.Int(v);
        }

        private static AttResult CheckWechatApply(SqlSession db, SupplyInput x, int? excludeId)
        {
            var rows = db.QueryRows(@"SELECT ID_KEY, Apply_No, Apply_Type, Status, Supply_Date, Supply_Time, Supply_Class, Appeal_Date, Appeal_Time, Appeal_Type, Target_Table, Target_Ids
  FROM dbo.WX_KQ_Apply WHERE Person_ID=@p AND Status IN (0,1) AND Apply_Type IN ('resign','appeal') ORDER BY ID_KEY DESC", SqlSession.P("@p", x.PersonId));
            foreach (var r in rows)
            {
                if (excludeId.HasValue)
                {
                    var targets = Att.Str(r["Target_Ids"]).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
                    if (targets.Contains(excludeId.Value.ToString(CultureInfo.InvariantCulture))) continue;
                }
                var type = Att.Str(r["Apply_Type"]);
                string date, time; int cls;
                if (type == "resign")
                {
                    date = Att.Str(r["Supply_Date"]); time = Att.Str(r["Supply_Time"]); cls = Att.Int(r["Supply_Class"], 1);
                    string nt; if (NormalizeTime(time, out nt)) time = nt;
                }
                else
                {
                    date = Att.Str(r["Appeal_Date"]); time = Att.Str(r["Appeal_Time"]);
                    if (string.IsNullOrWhiteSpace(time)) time = (Att.Str(r["Appeal_Type"]).Contains("早退") ? "17:30" : "08:30");
                    string nt; if (NormalizeTime(time, out nt)) time = nt;
                    cls = Att.Int(r["Supply_Class"], 0);
                    if (cls == 0) cls = string.CompareOrdinal(time, "12:00") < 0 ? 1 : 2;
                    if (Att.Str(r["Appeal_Type"]).Contains("早退")) cls = 2;
                }
                if (!string.Equals(date, x.DateText, StringComparison.Ordinal)) continue;
                var sameTime = string.Equals(time, x.Time, StringComparison.Ordinal);
                var sameClass = cls == x.SupplyClass;
                if (!sameTime && !sameClass) continue;
                var applyNo = Att.Str(r["Apply_No"]); var status = Att.Int(r["Status"]);
                return AttResult.Fail(409, Exc.CodeSupplyDup,
                    "该人员当日已有" + Exc.ApplyTypeText(type) + "申请[" + applyNo + "，状态：" + Exc.StatusText(status) + "，" + date + " " + time + " / " + ClassText(cls) + "]，审批回写可能重复；如确需登记请确认强制保存",
                    new { type = "apply", applyNo, applyStatus = status, canForce = true, applyType = type });
            }
            return null;
        }

        private static AttResult CheckRealBrush(SqlSession db, SupplyInput x, out List<string> cards)
        {
            cards = new List<string>();
            var brushMinutes = 0;
            try { brushMinutes = Att.Int(db.Scalar("SELECT TOP 1 Param_Value FROM dbo.KQ_SysParam WHERE Param_Code='Brush_Time' ORDER BY Param_ID DESC"), 0); } catch { brushMinutes = 0; }
            var tokens = AttendanceExceptionMeta.LoadBrushTokens(db, x.PersonId, x.DateText);
            var target = TimeMinutes(x.Time);
            foreach (var t in tokens)
            {
                var tm = TimeMinutes(t);
                if (tm >= 0 && Math.Abs(tm - target) <= brushMinutes) cards.Add(t);
            }
            if (cards.Count == 0) return null;
            return AttResult.Fail(409, Exc.CodeSupplyDup,
                "该时刻已有真实刷卡记录（" + x.DateText + " " + string.Join("、", cards) + "，容差 ±" + brushMinutes + " 分钟），无需补卡；如确需补卡请确认强制保存",
                new { type = "brush", cards, brushTime = brushMinutes, canForce = true });
        }

        /// <summary>返回 null 表示可继续（可能带强制保存提示），否则返回冲突失败结果。</summary>
        private static AttResult CheckConflicts(SqlSession db, SupplyInput x, int? excludeId, bool force, bool checkBrushAndApply, List<string> warnings)
        {
            var dup = FindDuplicate(db, x, excludeId);
            if (dup > 0) return AttResult.Fail(409, Exc.CodeSupplyDup, "该人员当日该时刻已有补卡记录（ID_KEY=" + dup + "），请勿重复登记", new { type = "duplicate", existingId = dup });
            if (!checkBrushAndApply) return null;
            var applyFail = CheckWechatApply(db, x, excludeId);
            if (applyFail != null && !force) return applyFail;
            if (applyFail != null) warnings.Add("强制保存：该人员当日已有待审批或已通过的微信补签/申诉申请，审批回写可能重复");
            List<string> cards;
            var brushFail = CheckRealBrush(db, x, out cards);
            if (brushFail != null && !force) return brushFail;
            if (brushFail != null) warnings.Add("强制保存：该时刻已有真实刷卡记录[" + string.Join("、", cards) + "]");
            return null;
        }

        public static AttResult Create(AttSupplyRequest req, string kqAccount, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                SupplyInput input; Exc.PersonCtx person;
                fail = Validate(db, req, ctx, userNo, out input, out person);
                if (fail != null) return fail;
                var lockRes = "KQ.Exception.Person." + input.PersonId.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var warnings = new List<string>();
                        fail = CheckConflicts(db, input, null, req.Force, true, warnings);
                        if (fail != null) { db.Rollback(); return fail; }
                        var id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_SupplyTime(Person_ID, Supply_Date, Supply_Time, Supply_Reason, Supply_Class, Remark, User_No, Update_Date)
VALUES (@p, @d, @t, @sr, @c, @r, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                            SqlSession.P("@p", input.PersonId), SqlSession.P("@d", input.DateText), SqlSession.P("@t", input.Time), SqlSession.P("@sr", input.SupplyReason.Length == 0 ? null : input.SupplyReason),
                            SqlSession.P("@c", input.SupplyClass), SqlSession.P("@r", input.Remark.Length == 0 ? null : input.Remark), SqlSession.P("@u", Att.Cut(userNo, 20))), CultureInfo.InvariantCulture);
                        Exc.WriteLog(db, Table, id, 1, "*", null, Snapshot(input), 2, userNo, "BS 新增补卡登记" + (warnings.Count > 0 ? "（" + string.Join("；", warnings) + "）" : string.Empty));
                        var needRecalc = Exc.NeedRecalc(db, input.PersonId, input.Date);
                        Att.Audit(db, userNo, "exception", "create", Table, id.ToString(CultureInfo.InvariantCulture), null, Snapshot(input), "新增补卡登记" + (warnings.Count > 0 ? "；" + string.Join("；", warnings) : string.Empty));
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        warnings.Add(recalc);
                        if (env.Enabled) warnings.Add("新增单据为未审核状态，审核通过后才参与考勤计算");
                        return AttResult.Success(new { idKey = id, needRecalc, auditEnabled = env.Enabled, effective = !env.Enabled, warning = Exc.MergeWarnings(warnings.ToArray()), message = "补卡登记已保存" }, recalc, "补卡登记已保存");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        public static AttResult Update(int id, AttSupplyRequest req, string kqAccount, string userNo, string unlockToken)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                var old = Exc.LoadBillRow(db, Table, id);
                if (old == null) return AttResult.Fail(404, "40401", "补卡记录不存在或已被删除");
                long tokenLogId;
                fail = Exc.CheckAuditedWrite(db, env, Table, id, unlockToken, userNo, out tokenLogId);
                if (fail != null) return fail;
                SupplyInput input; Exc.PersonCtx person;
                fail = Validate(db, req, ctx, userNo, out input, out person);
                if (fail != null) return fail;
                var oldIsWechat = string.Equals(Exc.ColumnText(old, "User_No"), "WECHAT", StringComparison.OrdinalIgnoreCase);
                var keyChanged = Att.Int(old["Person_ID"]) != input.PersonId || Exc.ColumnText(old, "Supply_Date") != input.DateText ||
                    Exc.ColumnText(old, "Supply_Time") != input.Time || Att.Int(old["Supply_Class"]) != input.SupplyClass;
                var oldSnap = SnapshotRow(old); var newSnap = Snapshot(input);
                var lockRes = "KQ.Exception.Person." + input.PersonId.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var warnings = new List<string>();
                        fail = CheckConflicts(db, input, id, req.Force, keyChanged, warnings);
                        if (fail != null) { db.Rollback(); return fail; }
                        var newUserNo = oldIsWechat ? "WECHAT" : Att.Cut(userNo, 20);
                        var affected = db.Exec(@"UPDATE dbo.KQ_SupplyTime SET Person_ID=@p, Supply_Date=@d, Supply_Time=@t, Supply_Reason=@sr, Supply_Class=@c, Remark=@r, User_No=@u, Update_Date=GETDATE() WHERE ID_KEY=@id",
                            SqlSession.P("@p", input.PersonId), SqlSession.P("@d", input.DateText), SqlSession.P("@t", input.Time), SqlSession.P("@sr", input.SupplyReason.Length == 0 ? null : input.SupplyReason),
                            SqlSession.P("@c", input.SupplyClass), SqlSession.P("@r", input.Remark.Length == 0 ? null : input.Remark), SqlSession.P("@u", newUserNo), SqlSession.P("@id", id));
                        if (affected != 1) throw new InvalidOperationException("补卡登记修改影响行数为 " + affected);
                        Exc.ConsumeUnlockToken(db, tokenLogId, userNo);
                        Exc.WriteLog(db, Table, id, 2, "PersonId,SupplyDate,SupplyTime,SupplyClass,SupplyReason,Remark", oldSnap, newSnap, 2, userNo,
                            "BS 修改补卡登记" + (tokenLogId > 0 ? "（已审核单据已解锁授权）" : string.Empty) + (warnings.Count > 0 ? "（" + string.Join("；", warnings) + "）" : string.Empty));
                        var needRecalc = Exc.NeedRecalc(db, input.PersonId, input.Date);
                        Att.Audit(db, userNo, "exception", "update", Table, id.ToString(CultureInfo.InvariantCulture), oldSnap, newSnap, "修改补卡登记");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        warnings.Add(recalc);
                        if (tokenLogId > 0) warnings.Add("已审核单据经解锁授权修改，修改后需重新审核");
                        else if (env.Enabled) warnings.Add("修改后需重新审核");
                        return AttResult.Success(new { idKey = id, needRecalc, auditEnabled = env.Enabled, effective = env.Enabled ? Exc.IsAudited(db, Table, id) : true,
                            warning = Exc.MergeWarnings(warnings.ToArray()), message = "补卡登记已修改" }, recalc, "补卡登记已修改");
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
                if (old == null) return AttResult.Fail(404, "40401", "补卡记录不存在或已被删除");
                long tokenLogId;
                fail = Exc.CheckAuditedWrite(db, env, Table, id, unlockToken, userNo, out tokenLogId);
                if (fail != null) return fail;
                var oldIsWechat = string.Equals(Exc.ColumnText(old, "User_No"), "WECHAT", StringComparison.OrdinalIgnoreCase);
                if (oldIsWechat && (req == null || !req.Confirm))
                    return AttResult.Fail(400, Exc.CodeConfirm, "该单据由微信申请回写，删除后微信申请仍为“已通过”，考勤将恢复到无补卡状态；请确认后删除", new { requiresConfirm = true, billTable = Table, billId = id });
                var oldSnap = SnapshotRow(old);
                var pid = Att.Int(old["Person_ID"]); var date = Exc.ParseDateText(Exc.ColumnText(old, "Supply_Date"));
                var lockRes = "KQ.Exception.Person." + pid.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var affected = db.Exec("DELETE FROM dbo.KQ_SupplyTime WHERE ID_KEY=@id", SqlSession.P("@id", id));
                        if (affected != 1) throw new InvalidOperationException("补卡登记删除影响行数为 " + affected);
                        Exc.ConsumeUnlockToken(db, tokenLogId, userNo);
                        Exc.WriteLog(db, Table, id, 3, "*", oldSnap, null, 2, userNo, "BS 删除补卡登记" + (oldIsWechat ? "（微信回写单据，已二次确认）" : string.Empty));
                        var needRecalc = date.HasValue && Exc.NeedRecalc(db, pid, date.Value);
                        Att.Audit(db, userNo, "exception", "delete", Table, id.ToString(CultureInfo.InvariantCulture), oldSnap, null, "删除补卡登记");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new { idKey = id, deleted = true, needRecalc, warning = Exc.MergeWarnings(recalc, oldIsWechat ? "该单据由微信申请回写，删除后申请仍为已通过" : null, tokenLogId > 0 ? "已审核单据经解锁授权删除" : null), message = "补卡登记已删除" }, recalc, "补卡登记已删除");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        /* ==================== 批量 ==================== */

        public static AttResult BatchPreview(AttExtraBatchRequest req, string kqAccount, string userNo)
            => AttendanceExceptionBatchExtra.BatchPreview("supply", req, kqAccount, userNo);

        public static AttResult Batch(AttExtraBatchRequest req, string kqAccount, string userNo)
            => AttendanceExceptionBatchExtra.Batch("supply", req, kqAccount, userNo);
    }
}
