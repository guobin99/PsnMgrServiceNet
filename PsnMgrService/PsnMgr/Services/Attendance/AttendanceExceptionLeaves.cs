using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>请假登记：KQ_Leave 单人 CRUD、跨天按天拆分、批量请假（同步调用 KQ_pd_BatchUpdateLeave / 异步作业分片）。</summary>
    public static class AttendanceExceptionLeaves
    {
        private const string Table = Exc.TableLeave;

        private const string BaseSelect = @"
SELECT b.ID_KEY, b.Person_ID, b.Kind_No, b.Leave_Date, b.Leave_Hour, b.IsOutLeave, b.Leave_Sect, b.Remark, b.User_No, b.Update_Date,
       b.Leave_TimeBgn, b.Leave_TimeEnd,
       ISNULL(sp.Person_No,'') AS Person_No, ISNULL(sp.Person_Name,'') AS Person_Name, ISNULL(sp.Card_No,'') AS Card_No,
       ISNULL(sp.Dept_ID,0) AS Dept_ID, ISNULL(d.Dept_Name,'') AS Dept_Name,
       ISNULL(k.Kind_Name,'') AS Kind_Name, ISNULL(k.BS_Is_Enable,1) AS Kind_Enabled,
       CASE WHEN LTRIM(RTRIM(ISNULL(b.User_No,'')))='WECHAT' THEN 'WECHAT'
            WHEN EXISTS(SELECT 1 FROM dbo.BS_KqExceptionLog lg WHERE lg.Bill_Table='KQ_Leave' AND lg.Bill_ID=b.ID_KEY AND lg.Source=2) THEN 'BS'
            ELSE 'CS' END AS Source
  FROM dbo.KQ_Leave b
  LEFT JOIN dbo.ST_Person sp ON sp.Person_ID=b.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID=sp.Dept_ID
  LEFT JOIN dbo.KQ_LeaveKind k ON k.Kind_No=b.Kind_No";

        private class LeaveInput
        {
            public int PersonId;
            public string KindNo;
            public DateTime Date;
            public string DateText;
            public double LeaveHour;
            public bool IsOutLeave;
            public int LeaveSect;
            public string Remark;
            public string TimeBgn;
            public string TimeEnd;
            public DateTime? BgnDt;
            public DateTime? EndDt;
            public int IdKey;
        }

        private class BatchCtx
        {
            public DateTime Bgn;
            public DateTime End;
            public int Days;
            public List<int> PersonIds;
            public List<Exc.PersonCtx> Valid;
            public List<int> Invalid;
            public string KindNo;
            public double Hour;
            public bool IsOut;
            public int Sect;
            public string Remark;
            public DateTime Tb;
            public DateTime Te;
            public string RequestHash;
            public string ParamDesc;
            public int TotalSlots;
            public List<string> Warnings = new List<string>();
        }

        private static Dictionary<string, object> MapRow(Dictionary<string, object> r, Exc.AuditEnv env, HashSet<int> audited, Dictionary<int, Dictionary<string, object>> applies)
        {
            var id = Att.Int(r["ID_KEY"]);
            var source = Att.Str(r["Source"]);
            Dictionary<string, object> apply = null;
            if (source == "WECHAT") applies.TryGetValue(id, out apply);
            var isAudited = env.Enabled && audited.Contains(id);
            var hour = Exc.ColumnDouble(r, "Leave_Hour");
            var tb = r["Leave_TimeBgn"] == null ? string.Empty : Att.Str(r["Leave_TimeBgn"]);
            var te = r["Leave_TimeEnd"] == null ? string.Empty : Att.Str(r["Leave_TimeEnd"]);
            var crossDay = tb.Length >= 10 && te.Length >= 10 && !string.Equals(tb.Substring(0, 10), te.Substring(0, 10), StringComparison.Ordinal);
            var sect = Att.Int(r["Leave_Sect"]);
            return new Dictionary<string, object>
            {
                { "idKey", id }, { "personId", Att.Int(r["Person_ID"]) }, { "personNo", Att.Str(r["Person_No"]) }, { "personName", Att.Str(r["Person_Name"]) },
                { "cardNo", Att.Str(r["Card_No"]) }, { "deptId", Att.Int(r["Dept_ID"]) }, { "deptName", Att.Str(r["Dept_Name"]) },
                { "kindNo", Att.Str(r["Kind_No"]) }, { "kindName", Att.Str(r["Kind_Name"]) }, { "kindEnabled", Att.Bool(r["Kind_Enabled"], true) },
                { "leaveDate", Att.Str(r["Leave_Date"]) }, { "date", Att.Str(r["Leave_Date"]) }, { "leaveHour", hour },
                { "hourText", hour == 0 ? "整天" : Math.Round(hour, 2).ToString("0.##", CultureInfo.InvariantCulture) + " 小时" },
                { "isOutLeave", Exc.ColumnBool(r, "IsOutLeave") }, { "leaveSect", sect }, { "sectText", sect == 0 ? "不分段" : "第 " + sect + " 段" },
                { "leaveTimeBgn", tb }, { "leaveTimeEnd", te }, { "remark", r["Remark"] == null ? string.Empty : Att.Str(r["Remark"]) },
                { "userNo", r["User_No"] == null ? string.Empty : Att.Str(r["User_No"]) }, { "updateDate", Exc.ApiDateTime(r["Update_Date"]) },
                { "source", source }, { "sourceText", Exc.SourceText(source, Table, apply, r["Remark"] == null ? string.Empty : Att.Str(r["Remark"])) },
                { "sourceApply", apply }, { "crossDay", crossDay }, { "outOfBsRange", hour < 0 || hour > 24 },
                { "audited", isAudited }, { "auditState", env.Enabled ? (isAudited ? 1 : 0) : 0 }, { "auditText", env.Enabled ? (isAudited ? "已审核" : "未审核") : "未启用" },
                { "locked", isAudited }, { "effective", env.Enabled ? isAudited : true },
            };
        }

        public static AttResult List(string kqAccount, string userNo, int? deptId, string dateBgn, string dateEnd, string keyword, string kindNo, string source, int? auditState, int? personId, int page, int pageSize)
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
                    return AttResult.Success(new { items = new object[0], total = 0, page, pageSize, auditEnabled = env.Enabled, auditDegraded = env.Degraded, auditWarning = env.Warning, summary = new { count = 0, totalHours = 0.0 } });
                var applies = Exc.LoadSourceApplies(db, Table);
                var raw = db.QueryRows(BaseSelect + " ORDER BY b.Leave_Date DESC, b.ID_KEY DESC").Select(r => MapRow(r, env, new HashSet<int>(), applies)).ToList();
                var kw = (keyword ?? string.Empty).Trim();
                var dBgn = (dateBgn ?? string.Empty).Trim();
                var dEnd = (dateEnd ?? string.Empty).Trim();
                var kind = (kindNo ?? string.Empty).Trim();
                raw = raw.Where(x =>
                    (scope == null || scope.Contains(Convert.ToInt32(x["deptId"]))) &&
                    (personId == null || Convert.ToInt32(x["personId"]) == personId.Value) &&
                    (dBgn.Length == 0 || string.CompareOrdinal(Convert.ToString(x["leaveDate"]), dBgn) >= 0) &&
                    (dEnd.Length == 0 || string.CompareOrdinal(Convert.ToString(x["leaveDate"]), dEnd) <= 0) &&
                    (kind.Length == 0 || string.Equals(Convert.ToString(x["kindNo"]), kind, StringComparison.OrdinalIgnoreCase)) &&
                    Exc.MatchesSource(Convert.ToString(x["source"]), source) &&
                    (kw.Length == 0 || (Convert.ToString(x["personNo"]) + " " + Convert.ToString(x["personName"]) + " " + Convert.ToString(x["cardNo"])).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                ).ToList();
                if (env.Enabled && auditState.HasValue)
                    raw = raw.Where(x => Convert.ToInt32(x["auditState"]) == (auditState.Value == 1 ? 1 : 0)).ToList();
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
                var summary = new { count = raw.Count, totalHours = Math.Round(raw.Sum(x => Convert.ToDouble(x["leaveHour"])), 2) };
                return AttResult.Success(new { items = pageRows, total, page, pageSize, auditEnabled = env.Enabled, auditDegraded = env.Degraded, auditWarning = env.Warning, summary }, env.Warning);
            }
        }

        public static AttResult Get(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var env = Exc.LoadAuditEnv(db);
                var r = db.QuerySingleRow(BaseSelect + " WHERE b.ID_KEY=@id", SqlSession.P("@id", id));
                if (r == null) return AttResult.Fail(404, "40401", "请假记录不存在或已被删除");
                var applies = Exc.LoadSourceApplies(db, Table);
                var audited = env.Enabled ? Exc.LoadAuditedIds(db, Table, new[] { id }) : new HashSet<int>();
                var dto = MapRow(r, env, audited, applies);
                return AttResult.Success(dto, env.Warning);
            }
        }

        /* ==================== 校验 ==================== */

        private static AttResult Validate(SqlSession db, AttLeaveRequest req, AttAccountCtx ctx, string userNo, out LeaveInput input, out Exc.PersonCtx person, out List<string> warnings)
        {
            input = new LeaveInput(); person = null; warnings = new List<string>();
            if (req == null) return AttResult.Fail(400, Exc.CodeParam, "请求内容不能为空");
            var fail = Exc.ValidatePerson(db, req.PersonId, userNo, out person);
            if (fail != null) return fail;
            fail = Exc.ValidateDate(req.LeaveDate, ctx, "请假日期");
            if (fail != null) return fail;
            input.PersonId = req.PersonId;
            input.Date = Exc.ParseDateText(req.LeaveDate).Value;
            input.DateText = Att.DateText(input.Date);
            input.KindNo = (req.KindNo ?? string.Empty).Trim().ToUpperInvariant();
            if (input.KindNo.Length == 0) return AttResult.Fail(400, Exc.CodeKind, "请选择假种");
            var kind = db.QuerySingleRow("SELECT Kind_No, Kind_Name, ISNULL(BS_Is_Enable,1) AS Enabled FROM dbo.KQ_LeaveKind WHERE Kind_No=@k", SqlSession.P("@k", input.KindNo));
            if (kind == null) return AttResult.Fail(409, Exc.CodeKind, "假种[" + input.KindNo + "]不存在");
            if (!Att.Bool(kind["Enabled"], true)) return AttResult.Fail(409, Exc.CodeKind, "假种[" + Att.Str(kind["Kind_Name"]) + "]已停用，不可登记请假");
            var hour = req.LeaveHour ?? 0;
            if (double.IsNaN(hour) || double.IsInfinity(hour) || hour < 0 || hour > 24)
                return AttResult.Fail(400, Exc.CodeParam, "请假时长须在 0–24 小时之间（0 表示整天）");
            input.LeaveHour = Math.Round(hour, 2);
            input.LeaveSect = req.LeaveSect ?? 0;
            if (input.LeaveSect < 0 || input.LeaveSect > 5) return AttResult.Fail(400, Exc.CodeParam, "段次取值范围为 0–5（0 表示不区分段次）");
            input.IsOutLeave = req.IsOutLeave ?? false;
            input.Remark = (req.Remark ?? string.Empty).Trim();
            if (Att.DbLen(input.Remark) > 100) return AttResult.Fail(400, Exc.CodeParam, "备注长度不能超过 100 字节");

            var tbRaw = (req.LeaveTimeBgn ?? string.Empty).Trim();
            var teRaw = (req.LeaveTimeEnd ?? string.Empty).Trim();
            if (tbRaw.Length > 0 || teRaw.Length > 0)
            {
                if (tbRaw.Length == 0 || teRaw.Length == 0) return AttResult.Fail(400, Exc.CodeParam, "请假时段起止时间必须同时填写");
                DateTime tb, te; string tbN, teN;
                if (!Exc.TryParseMinute(tbRaw, out tb, out tbN) || !Exc.TryParseMinute(teRaw, out te, out teN))
                    return AttResult.Fail(400, Exc.CodeParam, "请假时段格式应为 yyyy-MM-dd HH:mm:ss");
                if (tb >= te) return AttResult.Fail(400, Exc.CodeParam, "请假时段开始时间必须早于结束时间");
                if (tb.Date != input.Date) return AttResult.Fail(400, Exc.CodeParam, "请假时段开始日期应与请假日期一致（" + input.DateText + "）");
                if (te.Date != tb.Date)
                {
                    input.IsOutLeave = true;
                    warnings.Add("跨天请假时段：系统已自动置“段内外出/跨天”=是；跨出的次日部分仍归属请假起始日账套");
                }
                input.BgnDt = tb; input.EndDt = te; input.TimeBgn = tbN; input.TimeEnd = teN;
            }

            if (input.LeaveSect > 0)
            {
                var cls = Exc.EffectiveClassNo(db, input.PersonId, person.ClassNo, input.DateText, true);
                var secCount = Exc.SectionCount(db, cls);
                if (secCount > 0 && input.LeaveSect > secCount)
                    return AttResult.Fail(400, Exc.CodeParam, "人员当日班次[" + cls + "]仅有 " + secCount + " 个段次，第 " + input.LeaveSect + " 段不存在");
                if (secCount == 0)
                    warnings.Add("无法判定人员当日班次段次数量，未校验段次是否对应实际班次段");
            }
            return null;
        }

        private static int FindDuplicate(SqlSession db, int personId, string dateText, string kindNo, int? excludeId)
        {
            var sql = "SELECT TOP 1 ID_KEY FROM dbo.KQ_Leave WITH (UPDLOCK, ROWLOCK) WHERE Person_ID=@p AND Leave_Date=@d AND Kind_No=@k" + (excludeId.HasValue ? " AND ID_KEY<>@ex" : "") + " ORDER BY ID_KEY";
            object v;
            if (excludeId.HasValue) v = db.Scalar(sql, SqlSession.P("@p", personId), SqlSession.P("@d", dateText), SqlSession.P("@k", kindNo), SqlSession.P("@ex", excludeId.Value));
            else v = db.Scalar(sql, SqlSession.P("@p", personId), SqlSession.P("@d", dateText), SqlSession.P("@k", kindNo));
            return v == null ? 0 : Att.Int(v);
        }

        /// <summary>微信请假申请区间重叠检查（Status=0/1，排除当前更新单据自身回写的申请）。</summary>
        private static AttResult CheckWechatOverlap(SqlSession db, LeaveInput input, int? excludeId)
        {
            var newStart = input.BgnDt ?? input.Date;
            var newEnd = input.EndDt ?? input.Date.AddDays(1);
            var rows = db.QueryRows(@"SELECT ID_KEY, Apply_No, Apply_Type, Status, Leave_Bgn, Leave_End, Target_Table, Target_Ids
  FROM dbo.WX_KQ_Apply WHERE Person_ID=@p AND Apply_Type='leave' AND Status IN (0,1) AND Leave_Bgn IS NOT NULL AND Leave_End IS NOT NULL ORDER BY ID_KEY DESC",
                SqlSession.P("@p", input.PersonId));
            foreach (var r in rows)
            {
                if (excludeId.HasValue)
                {
                    var targetIds = Att.Str(r["Target_Ids"]).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
                    if (targetIds.Contains(excludeId.Value.ToString(CultureInfo.InvariantCulture))) continue;
                }
                DateTime ab, ae; string tmp;
                if (!Exc.TryParseMinute(Att.Str(r["Leave_Bgn"]), out ab, out tmp) || !Exc.TryParseMinute(Att.Str(r["Leave_End"]), out ae, out tmp)) continue;
                if (ab < newEnd && ae > newStart)
                {
                    var applyNo = Att.Str(r["Apply_No"]);
                    var status = Att.Int(r["Status"]);
                    return AttResult.Fail(409, Exc.CodeLeaveDup,
                        "与微信请假申请[" + applyNo + "，状态：" + Exc.StatusText(status) + "，时段 " + ab.ToString("yyyy-MM-dd HH:mm") + " ~ " + ae.ToString("yyyy-MM-dd HH:mm") + "]时间区间重叠，请先处理该申请",
                        new { type = "apply", applyNo, applyStatus = status });
                }
            }
            return null;
        }

        private static string Snapshot(LeaveInput x)
        {
            return Exc.Snap("Person_ID", x.PersonId, "Kind_No", x.KindNo, "Leave_Date", x.DateText, "Leave_Hour", Exc.Round2(x.LeaveHour), "IsOutLeave", x.IsOutLeave,
                "Leave_Sect", x.LeaveSect, "Leave_TimeBgn", x.TimeBgn, "Leave_TimeEnd", x.TimeEnd, "Remark", x.Remark);
        }

        private static string SnapshotRow(Dictionary<string, object> r)
        {
            return Exc.Snap("Person_ID", Att.Int(r["Person_ID"]), "Kind_No", Att.Str(r["Kind_No"]), "Leave_Date", Att.Str(r["Leave_Date"]), "Leave_Hour", Exc.Round2(Exc.ColumnDouble(r, "Leave_Hour")),
                "IsOutLeave", Exc.ColumnBool(r, "IsOutLeave"), "Leave_Sect", Att.Int(r["Leave_Sect"]), "Leave_TimeBgn", Att.Str(r["Leave_TimeBgn"]), "Leave_TimeEnd", Att.Str(r["Leave_TimeEnd"]), "Remark", Att.Str(r["Remark"]));
        }

        private static int InsertRow(SqlSession db, LeaveInput x, string userNo)
        {
            var id = db.Scalar(@"INSERT INTO dbo.KQ_Leave(Person_ID, Kind_No, Leave_Date, Leave_Hour, IsOutLeave, Leave_Sect, Remark, User_No, Leave_TimeBgn, Leave_TimeEnd, Update_Date)
VALUES (@p, @k, @d, @h, @o, @s, @r, @u, @b, @e, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                SqlSession.P("@p", x.PersonId), SqlSession.P("@k", x.KindNo), SqlSession.P("@d", x.DateText), SqlSession.P("@h", x.LeaveHour),
                SqlSession.P("@o", x.IsOutLeave ? 1 : 0), SqlSession.P("@s", x.LeaveSect), SqlSession.P("@r", x.Remark.Length == 0 ? null : x.Remark),
                SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@b", x.TimeBgn), SqlSession.P("@e", x.TimeEnd));
            return Convert.ToInt32(id, CultureInfo.InvariantCulture);
        }

        private static List<LeaveInput> BuildTargets(LeaveInput input, bool splitByDay, List<string> warnings, out AttResult fail)
        {
            fail = null;
            var list = new List<LeaveInput>();
            if (!splitByDay || !input.BgnDt.HasValue || !input.EndDt.HasValue || input.BgnDt.Value.Date == input.EndDt.Value.Date)
            {
                list.Add(input);
                return list;
            }
            var totalSpan = (input.EndDt.Value - input.BgnDt.Value).TotalHours;
            if (totalSpan <= 0) { fail = AttResult.Fail(400, Exc.CodeParam, "请假时段无效"); return list; }
            var cursor = input.BgnDt.Value;
            while (cursor < input.EndDt.Value)
            {
                var segEnd = cursor.Date.AddDays(1) < input.EndDt.Value ? cursor.Date.AddDays(1) : input.EndDt.Value;
                var segHours = (segEnd - cursor).TotalHours;
                var rowHours = input.LeaveHour <= 0 ? Math.Round(segHours, 2) : Math.Round(input.LeaveHour * segHours / totalSpan, 2);
                list.Add(new LeaveInput
                {
                    PersonId = input.PersonId, KindNo = input.KindNo, Date = cursor.Date, DateText = Att.DateText(cursor.Date), LeaveHour = rowHours,
                    IsOutLeave = true, LeaveSect = input.LeaveSect, Remark = input.Remark,
                    TimeBgn = cursor.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), TimeEnd = segEnd.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    BgnDt = cursor, EndDt = segEnd,
                });
                cursor = segEnd;
            }
            warnings.Add("按天拆分：跨天请假已拆分为 " + list.Count + " 条逐日记录（每天一条，时段与时长按天切分）");
            return list;
        }

        /* ==================== 单人新增 / 修改 / 删除 ==================== */

        public static AttResult Create(AttLeaveRequest req, string kqAccount, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                LeaveInput input; Exc.PersonCtx person; List<string> warnings;
                fail = Validate(db, req, ctx, userNo, out input, out person, out warnings);
                if (fail != null) return fail;
                var lockRes = "KQ.Exception.Person." + input.PersonId.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        List<LeaveInput> targets = null;
                        fail = null;
                        targets = BuildTargets(input, req.SplitByDay, warnings, out fail);
                        if (fail != null) { db.Rollback(); return fail; }
                        foreach (var t in targets)
                        {
                            if (!Exc.InAccount(ctx, t.Date)) { db.Rollback(); return AttResult.Fail(409, Exc.CodeDate, "按天拆分后的日期[" + t.DateText + "]超出当前账套区间，无法拆分保存"); }
                            var dup = FindDuplicate(db, t.PersonId, t.DateText, t.KindNo, null);
                            if (dup > 0)
                            {
                                db.Rollback();
                                return AttResult.Fail(409, Exc.CodeLeaveDup, "该人员当日已有该假种请假（ID_KEY=" + dup + "），请勿重复登记", new { existingId = dup });
                            }
                            fail = CheckWechatOverlap(db, t, null);
                            if (fail != null) { db.Rollback(); return fail; }
                            var id = InsertRow(db, t, userNo);
                            if (id <= 0) throw new InvalidOperationException("写入请假记录失败");
                            t.IdKey = id;
                            Exc.WriteLog(db, Table, id, 1, "*", null, Snapshot(t), 2, userNo, "BS 新增请假登记" + (targets.Count > 1 ? "（按天拆分）" : string.Empty));
                        }
                        var ids = targets.Select(t => t.IdKey).ToList();
                        var needRecalc = targets.Any(t => Exc.NeedRecalc(db, t.PersonId, t.Date));
                        var w = Exc.MergeWarnings(warnings.ToArray());
                        Att.Audit(db, userNo, "exception", "create", Table, string.Join(",", ids), null, Snapshot(targets[0]),
                            "新增请假登记 人员=" + input.PersonId + " 日期=" + input.DateText + " 假种=" + input.KindNo + " 时长=" + Exc.Round2(input.LeaveHour) + " 条数=" + targets.Count);
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new
                        {
                            idKey = targets[0].IdKey, items = targets.Select(t => new { idKey = t.IdKey, leaveDate = t.DateText, leaveTimeBgn = t.TimeBgn, leaveTimeEnd = t.TimeEnd, leaveHour = t.LeaveHour, isOutLeave = t.IsOutLeave }).ToList(),
                            needRecalc, auditEnabled = env.Enabled, effective = !env.Enabled, warning = Exc.MergeWarnings(w, recalc, env.Enabled ? "新增单据为未审核状态，审核通过后才参与考勤计算" : null),
                            message = "请假登记已保存" + (targets.Count > 1 ? "，共拆分 " + targets.Count + " 条" : string.Empty),
                        }, recalc, "请假登记已保存");
                    }
                    catch
                    {
                        db.Rollback();
                        throw;
                    }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        public static AttResult Update(int id, AttLeaveRequest req, string kqAccount, string userNo, string unlockToken)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                var old = Exc.LoadBillRow(db, Table, id);
                if (old == null) return AttResult.Fail(404, "40401", "请假记录不存在或已被删除");
                long tokenLogId;
                fail = Exc.CheckAuditedWrite(db, env, Table, id, unlockToken, userNo, out tokenLogId);
                if (fail != null) return fail;
                LeaveInput input; Exc.PersonCtx person; List<string> warnings;
                fail = Validate(db, req, ctx, userNo, out input, out person, out warnings);
                if (fail != null) return fail;
                var oldIsWechat = string.Equals(Exc.ColumnText(old, "User_No"), "WECHAT", StringComparison.OrdinalIgnoreCase);
                var oldSnap = SnapshotRow(old);
                var lockRes = "KQ.Exception.Person." + input.PersonId.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var dup = FindDuplicate(db, input.PersonId, input.DateText, input.KindNo, id);
                        if (dup > 0 && dup != id)
                        {
                            db.Rollback();
                            return AttResult.Fail(409, Exc.CodeLeaveDup, "该人员当日已有该假种请假（ID_KEY=" + dup + "），请勿重复登记", new { existingId = dup });
                        }
                        if (!oldIsWechat)
                        {
                            fail = CheckWechatOverlap(db, input, id);
                            if (fail != null) { db.Rollback(); return fail; }
                        }
                        var newUserNo = oldIsWechat ? "WECHAT" : Att.Cut(userNo, 20);
                        var affected = db.Exec(@"UPDATE dbo.KQ_Leave SET Person_ID=@p, Kind_No=@k, Leave_Date=@d, Leave_Hour=@h, IsOutLeave=@o, Leave_Sect=@s, Remark=@r, User_No=@u,
       Leave_TimeBgn=@b, Leave_TimeEnd=@e, Update_Date=GETDATE() WHERE ID_KEY=@id",
                            SqlSession.P("@p", input.PersonId), SqlSession.P("@k", input.KindNo), SqlSession.P("@d", input.DateText), SqlSession.P("@h", input.LeaveHour),
                            SqlSession.P("@o", input.IsOutLeave ? 1 : 0), SqlSession.P("@s", input.LeaveSect), SqlSession.P("@r", input.Remark.Length == 0 ? null : input.Remark),
                            SqlSession.P("@u", newUserNo), SqlSession.P("@b", input.TimeBgn), SqlSession.P("@e", input.TimeEnd), SqlSession.P("@id", id));
                        if (affected != 1) throw new InvalidOperationException("请假记录修改影响行数为 " + affected);
                        Exc.ConsumeUnlockToken(db, tokenLogId, userNo);
                        Exc.WriteLog(db, Table, id, 2, "PersonId,KindNo,LeaveDate,LeaveHour,IsOutLeave,LeaveSect,LeaveTimeBgn,LeaveTimeEnd,Remark", oldSnap, Snapshot(input), 2, userNo,
                            "BS 修改请假登记" + (tokenLogId > 0 ? "（已审核单据已解锁授权）" : string.Empty));
                        var needRecalc = Exc.NeedRecalc(db, input.PersonId, input.Date);
                        Att.Audit(db, userNo, "exception", "update", Table, id.ToString(CultureInfo.InvariantCulture), oldSnap, Snapshot(input), "修改请假登记");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        var warns = new List<string>(warnings);
                        if (tokenLogId > 0) warns.Add("已审核单据经解锁授权修改，修改后需重新审核");
                        else if (env.Enabled) warns.Add("修改后需重新审核");
                        warns.Add(recalc);
                        return AttResult.Success(new { idKey = id, needRecalc, auditEnabled = env.Enabled, effective = env.Enabled ? Exc.IsAudited(db, Table, id) : true,
                            warning = Exc.MergeWarnings(warns.ToArray()), message = "请假登记已修改" }, recalc, "请假登记已修改");
                    }
                    catch
                    {
                        db.Rollback();
                        throw;
                    }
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
                if (old == null) return AttResult.Fail(404, "40401", "请假记录不存在或已被删除");
                long tokenLogId;
                fail = Exc.CheckAuditedWrite(db, env, Table, id, unlockToken, userNo, out tokenLogId);
                if (fail != null) return fail;
                var oldIsWechat = string.Equals(Exc.ColumnText(old, "User_No"), "WECHAT", StringComparison.OrdinalIgnoreCase);
                if (oldIsWechat && (req == null || !req.Confirm))
                    return AttResult.Fail(400, Exc.CodeConfirm, "该单据由微信申请回写，删除后微信申请仍为“已通过”，考勤将恢复到无请假状态；请确认后删除", new { requiresConfirm = true, billTable = Table, billId = id });
                var oldSnap = SnapshotRow(old);
                var pid = Att.Int(old["Person_ID"]);
                var date = Exc.ParseDateText(Exc.ColumnText(old, "Leave_Date"));
                var lockRes = "KQ.Exception.Person." + pid.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "该人员有其他考勤异常单据正在保存，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var affected = db.Exec("DELETE FROM dbo.KQ_Leave WHERE ID_KEY=@id", SqlSession.P("@id", id));
                        if (affected != 1) throw new InvalidOperationException("请假记录删除影响行数为 " + affected);
                        Exc.ConsumeUnlockToken(db, tokenLogId, userNo);
                        Exc.WriteLog(db, Table, id, 3, "*", oldSnap, null, 2, userNo, "BS 删除请假登记" + (oldIsWechat ? "（微信回写单据，已二次确认）" : string.Empty));
                        var needRecalc = date.HasValue && Exc.NeedRecalc(db, pid, date.Value);
                        Att.Audit(db, userNo, "exception", "delete", Table, id.ToString(CultureInfo.InvariantCulture), oldSnap, null, "删除请假登记");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        return AttResult.Success(new { idKey = id, deleted = true, needRecalc, warning = Exc.MergeWarnings(recalc, oldIsWechat ? "该单据由微信申请回写，删除后申请仍为已通过" : null, tokenLogId > 0 ? "已审核单据经解锁授权删除" : null), message = "请假登记已删除" }, recalc, "请假登记已删除");
                    }
                    catch
                    {
                        db.Rollback();
                        throw;
                    }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        /* ==================== 批量请假 ==================== */

        private static AttResult BuildBatch(SqlSession db, AttLeaveBatchRequest req, AttAccountCtx ctx, string userNo, out BatchCtx bctx)
        {
            bctx = new BatchCtx();
            if (req == null) return AttResult.Fail(400, Exc.CodeParam, "请求内容不能为空");
            DateTime bgn, end;
            if (!Att.IsDate((req.DateBgn ?? string.Empty).Trim(), out bgn) || !Att.IsDate((req.DateEnd ?? string.Empty).Trim(), out end))
                return AttResult.Fail(400, Exc.CodeBatchParam, "批量请假的起止日期格式应为 yyyy-MM-dd");
            if (end < bgn) return AttResult.Fail(400, Exc.CodeBatchParam, "批量请假结束日期不能早于开始日期");
            if (!Exc.InAccount(ctx, bgn) || !Exc.InAccount(ctx, end))
                return AttResult.Fail(409, Exc.CodeDate, "批量请假起止日期必须落在当前账套区间内");
            bctx.Bgn = bgn; bctx.End = end; bctx.Days = (end - bgn).Days + 1;
            if (bctx.Days > 366) return AttResult.Fail(400, Exc.CodeBatchParam, "批量请假单次日期跨度不能超过 366 天");
            var ids = (req.PersonIds ?? new List<int>()).Where(i => i > 0).Distinct().ToList();
            if (ids.Count == 0) return AttResult.Fail(400, Exc.CodeBatchParam, "请至少选择一名人员");
            if (ids.Count > 5000) return AttResult.Fail(400, Exc.CodeBatchParam, "单次批量请假人员不能超过 5000 人");
            bctx.PersonIds = ids;
            bctx.KindNo = (req.KindNo ?? string.Empty).Trim().ToUpperInvariant();
            var kind = db.QuerySingleRow("SELECT Kind_No, Kind_Name, ISNULL(BS_Is_Enable,1) AS Enabled FROM dbo.KQ_LeaveKind WHERE Kind_No=@k", SqlSession.P("@k", bctx.KindNo));
            if (kind == null || !Att.Bool(kind["Enabled"], true))
                return AttResult.Fail(409, Exc.CodeKind, kind == null ? "假种[" + bctx.KindNo + "]不存在" : "假种[" + Att.Str(kind["Kind_Name"]) + "]已停用，不可批量登记请假");
            var hour = req.LeaveHour ?? 0;
            if (double.IsNaN(hour) || double.IsInfinity(hour) || hour < 0 || hour > 24)
                return AttResult.Fail(400, Exc.CodeParam, "请假时长须在 0–24 小时之间（0 表示整天）");
            bctx.Hour = Math.Round(hour, 2);
            bctx.Sect = req.LeaveSect ?? 0;
            if (bctx.Sect < 0 || bctx.Sect > 5) return AttResult.Fail(400, Exc.CodeParam, "段次取值范围为 0–5");
            bctx.IsOut = req.IsOutLeave ?? false;
            bctx.Remark = (req.Remark ?? string.Empty).Trim();
            if (Att.DbLen(bctx.Remark) > 100) return AttResult.Fail(400, Exc.CodeParam, "备注长度不能超过 100 字节");
            bctx.Tb = bgn; bctx.Te = end.Date.AddHours(23).AddMinutes(59).AddSeconds(59);
            var tbRaw = (req.LeaveTimeBgn ?? string.Empty).Trim();
            var teRaw = (req.LeaveTimeEnd ?? string.Empty).Trim();
            if (tbRaw.Length > 0 || teRaw.Length > 0)
            {
                if (tbRaw.Length == 0 || teRaw.Length == 0) return AttResult.Fail(400, Exc.CodeParam, "批量请假时段起止时间必须同时填写");
                DateTime tb, te; string tbN, teN;
                if (!Exc.TryParseMinute(tbRaw, out tb, out tbN) || !Exc.TryParseMinute(teRaw, out te, out teN))
                    return AttResult.Fail(400, Exc.CodeParam, "请假时段格式应为 yyyy-MM-dd HH:mm:ss");
                if (tb >= te) return AttResult.Fail(400, Exc.CodeParam, "请假时段开始时间必须早于结束时间");
                bctx.Tb = tb; bctx.Te = te;
                if (tb.Date != te.Date) bctx.Warnings.Add("批量请假使用跨天时段时，CS 批量过程会把同一时段写入每天的记录；跨天假条建议改用单人登记并按天拆分");
            }
            bool unrestricted;
            var allowed = Att.AllowedDeptIds(db, userNo, out unrestricted);
            bctx.Valid = new List<Exc.PersonCtx>(); bctx.Invalid = new List<int>();
            foreach (var pid in ids)
            {
                var p = Exc.LoadPerson(db, pid);
                if (p == null || !p.Active) { bctx.Invalid.Add(pid); continue; }
                if (!unrestricted && !allowed.Contains(p.DeptId))
                    return AttResult.Fail(403, Att.CodeOutOfScope, "人员[" + p.PersonName + "]不在您的部门数据范围内，不能批量登记");
                bctx.Valid.Add(p);
            }
            if (bctx.Valid.Count == 0) return AttResult.Fail(409, Att.CodePerson, "所选人员均已停用或不存在，无法批量请假");
            bctx.TotalSlots = bctx.Valid.Count * bctx.Days;
            var raw = string.Join("|", new[] { "leave", Att.DateText(bgn), Att.DateText(end), string.Join(",", ids.OrderBy(x => x).Select(x => x.ToString(CultureInfo.InvariantCulture))),
                bctx.KindNo, Exc.Round2(bctx.Hour), bctx.IsOut ? "1" : "0", bctx.Sect.ToString(CultureInfo.InvariantCulture), bctx.Tb.ToString("yyyy-MM-dd HH:mm:ss"), bctx.Te.ToString("yyyy-MM-dd HH:mm:ss"), bctx.Remark });
            bctx.RequestHash = Hash(raw);
            bctx.ParamDesc = Exc.PackParams("h", Exc.Round2(bctx.Hour), "s", bctx.Sect.ToString(CultureInfo.InvariantCulture), "o", bctx.IsOut ? "1" : "0",
                "b", bctx.Tb.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), "e", bctx.Te.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), "r", Att.Cut(bctx.Remark, 60));
            return null;
        }

        private static string Hash(string raw)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(raw ?? string.Empty));
                return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        private class SlotStat
        {
            public int PersonId; public string Date; public string Action; public string Message; public int? ExistingId;
        }

        private static List<SlotStat> ComputeSlots(SqlSession db, BatchCtx bctx, bool lockRows)
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var existingIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var rows = db.QueryRows("SELECT ID_KEY, Person_ID, Leave_Date FROM dbo.KQ_Leave" + (lockRows ? " WITH (UPDLOCK, HOLDLOCK)" : string.Empty) +
                " WHERE Kind_No=@k AND Leave_Date>=@b AND Leave_Date<=@e", SqlSession.P("@k", bctx.KindNo), SqlSession.P("@b", Att.DateText(bctx.Bgn)), SqlSession.P("@e", Att.DateText(bctx.End)));
            foreach (var r in rows)
            {
                var key = Att.Int(r["Person_ID"]) + "|" + Att.Str(r["Leave_Date"]);
                existing.Add(key);
                if (!existingIds.ContainsKey(key)) existingIds[key] = Att.Int(r["ID_KEY"]);
            }
            var list = new List<SlotStat>();
            foreach (var p in bctx.Valid)
            {
                for (var d = bctx.Bgn; d <= bctx.End; d = d.AddDays(1))
                {
                    var ds = Att.DateText(d);
                    var key = p.PersonId + "|" + ds;
                    if (Exc.IsRestDay(p, d)) list.Add(new SlotStat { PersonId = p.PersonId, Date = ds, Action = "skipRest", Message = "休息日跳过" });
                    else if (existing.Contains(key)) list.Add(new SlotStat { PersonId = p.PersonId, Date = ds, Action = "skipExisting", Message = "已存在同人同日同假种记录，跳过", ExistingId = existingIds[key] });
                    else list.Add(new SlotStat { PersonId = p.PersonId, Date = ds, Action = "insert", Message = "将写入" });
                }
            }
            return list;
        }

        public static AttResult BatchPreview(AttLeaveBatchRequest req, string kqAccount, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Att.RequireAccount(db, kqAccount, false, out ctx);
                if (fail != null) return fail;
                BatchCtx bctx;
                fail = BuildBatch(db, req, ctx, userNo, out bctx);
                if (fail != null) return fail;
                var slots = ComputeSlots(db, bctx, false);
                var add = slots.Count(s => s.Action == "insert");
                var rest = slots.Count(s => s.Action == "skipRest");
                var exist = slots.Count(s => s.Action == "skipExisting");
                var prev = Att.RequireAccount(db, kqAccount, true, out ctx);
                var writable = prev == null;
                return AttResult.Success(new
                {
                    dateBgn = Att.DateText(bctx.Bgn), dateEnd = Att.DateText(bctx.End), days = bctx.Days,
                    validPersons = bctx.Valid.Count, invalidPersons = bctx.Invalid.Count, invalidPersonIds = bctx.Invalid,
                    totalSlots = bctx.TotalSlots, willInsert = add, skipRest = rest, skipExisting = exist,
                    skipped = rest + exist, requestHash = bctx.RequestHash, writable,
                    noWriteReason = writable ? null : prev.Message,
                    samples = slots.Take(100).Select(s => new { s.PersonId, s.Date, s.Action, s.Message }).ToList(),
                    warning = Exc.MergeWarnings(bctx.Warnings.Concat(bctx.Invalid.Count > 0 ? new[] { "有 " + bctx.Invalid.Count + " 名人员已停用或不存在，执行时将跳过" } : new string[0]).ToArray()),
                    estimatedAsync = bctx.Valid.Count > Att.ConfigInt(db, "Kq.Exception.BatchSyncLimit", 200) || bctx.Days > 31,
                });
            }
        }

        public static AttResult Batch(AttLeaveBatchRequest req, string kqAccount, string userNo)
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
                var limit = Math.Max(1, Att.ConfigInt(db, "Kq.Exception.BatchSyncLimit", 100));
                var async = bctx.Valid.Count > limit || bctx.Days > 31;
                var lockRes = "KQ.Exception.Batch." + ctx.AccountCode;
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeBatchConflict, "当前账套有其他批量登记作业正在保存，请稍后重试");
                try
                {
                    if (async)
                    {
                        db.Begin();
                        try
                        {
                            var jobId = AttendanceExceptionJobs.CreateJob(db, 1, ctx.AccountCode, Att.DateText(bctx.Bgn), Att.DateText(bctx.End), null, bctx.KindNo, bctx.ParamDesc,
                                bctx.TotalSlots, userNo, "排队中", 0);
                            var pendingItems = new List<AttendanceExceptionJobs.JobItem>();
                            foreach (var p in bctx.Valid)
                                for (var d = bctx.Bgn; d <= bctx.End; d = d.AddDays(1))
                                    pendingItems.Add(new AttendanceExceptionJobs.JobItem { PersonId = p.PersonId, Date = Att.DateText(d), Message = "PENDING", Result = 3 });
                            AttendanceExceptionJobs.AddItems(db, jobId, pendingItems);
                            Att.Audit(db, userNo, "exception", "batch-leave", "BS_KqBatchJob", jobId.ToString(CultureInfo.InvariantCulture), null,
                                "persons=" + bctx.Valid.Count + " days=" + bctx.Days + " slots=" + bctx.TotalSlots, "批量请假转异步作业");
                            db.Commit();
                            return AttResult.Success(new
                            {
                                jobId, async = true, status = 0, statusText = AttendanceExceptionJobs.JobStatusText(0), total = bctx.TotalSlots, inserted = 0, skipped = 0, failed = 0,
                                invalidPersons = bctx.Invalid.Count, validPersons = bctx.Valid.Count, requestHash = bctx.RequestHash, needRecalc = false,
                                warning = Exc.MergeWarnings(bctx.Warnings.Concat(new[] { "人数超过 " + limit + " 人或跨度超过 31 天，已转后台作业分片执行，请在作业进度中查看结果" }).ToArray()),
                                message = "批量请假已提交后台作业",
                            });
                        }
                        catch { db.Rollback(); throw; }
                    }

                    db.Begin();
                    try
                    {
                        var slots = ComputeSlots(db, bctx, true);
                        var plus = slots.Where(s => s.Action == "insert").ToList();
                        db.Exec("IF OBJECT_ID('tempdb..#KQ_LeavePersons') IS NOT NULL DROP TABLE #KQ_LeavePersons; CREATE TABLE #KQ_LeavePersons(Person_ID int NOT NULL PRIMARY KEY);");
                        for (var i = 0; i < bctx.Valid.Count; i += 100)
                        {
                            var chunk = bctx.Valid.Skip(i).Take(100).ToList();
                            var vals = string.Join(",", Enumerable.Range(0, chunk.Count).Select(k => "(@p" + k + ")"));
                            var ps = Enumerable.Range(0, chunk.Count).Select(k => SqlSession.P("@p" + k, chunk[k].PersonId)).ToArray();
                            db.Exec("INSERT INTO #KQ_LeavePersons(Person_ID) VALUES " + vals, ps);
                        }
                        var procSql = @"
DECLARE @Row int;
EXEC dbo.KQ_pd_BatchUpdateLeave @TblName='KQ_Leave', @SelPersonTmp='#KQ_LeavePersons', @StartDate=@bgn, @EndDate=@end,
     @Kind_No=@kind, @Leave_Hour=@hour, @Leave_Sect=@sect, @IsOutLeave=@out, @User_No=@user, @Remark=@remark,
     @Leave_TimeBgn=@tb, @Leave_TimeEnd=@te, @Row=@Row OUTPUT;
SELECT @Row;";
                        var rowObj = db.Scalar(procSql, SqlSession.P("@bgn", bctx.Bgn), SqlSession.P("@end", bctx.End), SqlSession.P("@kind", Exc.ProcLiteral(bctx.KindNo)),
                            SqlSession.P("@hour", bctx.Hour), SqlSession.P("@sect", bctx.Sect), SqlSession.P("@out", bctx.IsOut ? 1 : 0), SqlSession.P("@user", Exc.ProcLiteral(userNo)),
                            SqlSession.P("@remark", Exc.ProcLiteral(bctx.Remark)), SqlSession.P("@tb", bctx.Tb), SqlSession.P("@te", bctx.Te));
                        var inserted = rowObj == null ? 0 : Att.Int(rowObj);
                        if (db.ScalarInt("SELECT OBJECT_ID('tempdb..#KQ_LeavePersons')") != 0)
                        {
                            try { db.Exec("DROP TABLE #KQ_LeavePersons"); } catch { }
                        }
                        var mismatch = inserted != plus.Count;
                        if (mismatch) bctx.Warnings.Add("并发冲突：存储过程实际写入 " + inserted + " 条，与预演应写入 " + plus.Count + " 条不一致，请核对明细");
                        var jobId = AttendanceExceptionJobs.CreateJob(db, 1, ctx.AccountCode, Att.DateText(bctx.Bgn), Att.DateText(bctx.End), null, bctx.KindNo, bctx.ParamDesc,
                            slots.Count, userNo, "批量请假同步执行", 1);
                        var plusIdx = 0;
                        var slotItems = new List<AttendanceExceptionJobs.JobItem>(slots.Count);
                        foreach (var s in slots)
                        {
                            if (s.Action == "insert")
                            {
                                var ok = !mismatch || plusIdx < inserted;
                                slotItems.Add(new AttendanceExceptionJobs.JobItem
                                {
                                    PersonId = s.PersonId, Date = s.Date,
                                    Message = mismatch && !ok ? "未写入：实际写入数少于预演，请核对" : "已写入",
                                    Result = ok ? 0 : 2,
                                });
                                plusIdx++;
                            }
                            else slotItems.Add(new AttendanceExceptionJobs.JobItem { PersonId = s.PersonId, Date = s.Date, Message = s.Message, Result = 1 });
                        }
                        AttendanceExceptionJobs.AddItems(db, jobId, slotItems);
                        AttendanceExceptionJobs.RefreshCounts(db, jobId, "批量请假完成：应写 " + plus.Count + " 条，实际写入 " + inserted + " 条，跳过 " + (slots.Count - plus.Count) + " 条" + (mismatch ? "（存在并发差异）" : string.Empty));
                        var needRecalc = inserted > 0 && Exc.NeedRecalc(db, bctx.Valid[0].PersonId, bctx.Bgn);
                        Att.Audit(db, userNo, "exception", "batch-leave", Table, jobId.ToString(CultureInfo.InvariantCulture), null,
                            "persons=" + bctx.Valid.Count + " days=" + bctx.Days + " inserted=" + inserted + " slots=" + slots.Count, "批量请假同步执行");
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        var warns = bctx.Warnings.Concat(bctx.Invalid.Count > 0 ? new[] { "有 " + bctx.Invalid.Count + " 名人员已停用或不存在，已跳过" } : new string[0]).Concat(needRecalc ? new[] { recalc } : new string[0]).ToArray();
                        return AttResult.Success(new
                        {
                            jobId, async = false, status = mismatch ? 3 : 2, statusText = AttendanceExceptionJobs.JobStatusText(mismatch ? 3 : 2), total = slots.Count,
                            inserted, skipped = slots.Count - plus.Count, willInsert = plus.Count, failed = mismatch ? Math.Abs(plus.Count - inserted) : 0,
                            invalidPersons = bctx.Invalid.Count, validPersons = bctx.Valid.Count, requestHash = bctx.RequestHash, needRecalc,
                            warning = Exc.MergeWarnings(warns), message = "批量请假完成：写入 " + inserted + " 条，跳过 " + (slots.Count - plus.Count) + " 条",
                        }, recalc, "批量请假完成");
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        /* ==================== 后台作业条目（一个条目 = 一人一日） ==================== */

        public static void ExecuteJobItem(SqlSession db, Dictionary<string, string> param, long jobId, int personId, string workDate, string operatorNo, out int result, out string message)
        {
            DateTime d;
            if (!Att.IsDate(workDate, out d)) { result = 2; message = "作业明细日期无效"; return; }
            string hText, sText, oText, bText, eText, remark;
            param.TryGetValue("h", out hText); param.TryGetValue("s", out sText); param.TryGetValue("o", out oText);
            param.TryGetValue("b", out bText); param.TryGetValue("e", out eText); param.TryGetValue("r", out remark);
            double hour; double.TryParse(hText ?? "0", NumberStyles.Any, CultureInfo.InvariantCulture, out hour);
            int sect; int.TryParse(sText ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out sect);
            var isOut = oText == "1";
            DateTime tb, te; string tmp;
            if (!Exc.TryParseMinute(bText, out tb, out tmp)) tb = d;
            if (!Exc.TryParseMinute(eText, out te, out tmp)) te = d.Date.AddHours(23).AddMinutes(59).AddSeconds(59);
            var job = db.QuerySingleRow("SELECT Kind_No FROM dbo.BS_KqBatchJob WHERE Job_ID=@j", SqlSession.P("@j", jobId));
            var kindNo = job == null ? string.Empty : Att.Str(job["Kind_No"]);
            db.Exec("IF OBJECT_ID('tempdb..#KQ_LeavePersons') IS NOT NULL DROP TABLE #KQ_LeavePersons; CREATE TABLE #KQ_LeavePersons(Person_ID int NOT NULL PRIMARY KEY);");
            db.Exec("INSERT INTO #KQ_LeavePersons(Person_ID) VALUES (@p)", SqlSession.P("@p", personId));
            var procSql = @"
DECLARE @Row int;
EXEC dbo.KQ_pd_BatchUpdateLeave @TblName='KQ_Leave', @SelPersonTmp='#KQ_LeavePersons', @StartDate=@bgn, @EndDate=@end,
     @Kind_No=@kind, @Leave_Hour=@hour, @Leave_Sect=@sect, @IsOutLeave=@out, @User_No=@user, @Remark=@remark,
     @Leave_TimeBgn=@tb, @Leave_TimeEnd=@te, @Row=@Row OUTPUT;
SELECT @Row;";
            var rowObj = db.Scalar(procSql, SqlSession.P("@bgn", d), SqlSession.P("@end", d), SqlSession.P("@kind", Exc.ProcLiteral(kindNo)), SqlSession.P("@hour", hour),
                SqlSession.P("@sect", sect), SqlSession.P("@out", isOut ? 1 : 0), SqlSession.P("@user", Exc.ProcLiteral(operatorNo)), SqlSession.P("@remark", Exc.ProcLiteral(remark ?? string.Empty)),
                SqlSession.P("@tb", tb), SqlSession.P("@te", te));
            var inserted = rowObj == null ? 0 : Att.Int(rowObj);
            try { db.Exec("DROP TABLE #KQ_LeavePersons"); } catch { }
            if (inserted > 0)
            {
                var idObj = db.Scalar("SELECT TOP 1 ID_KEY FROM dbo.KQ_Leave WHERE Person_ID=@p AND Leave_Date=@d AND Kind_No=@k ORDER BY ID_KEY DESC",
                    SqlSession.P("@p", personId), SqlSession.P("@d", workDate), SqlSession.P("@k", kindNo));
                var id = idObj == null ? 0 : Att.Int(idObj);
                if (id > 0)
                    Exc.WriteLog(db, Table, id, 1, "*", null, Exc.Snap("Person_ID", personId, "Kind_No", kindNo, "Leave_Date", workDate, "Leave_Hour", Exc.Round2(hour), "IsOutLeave", isOut, "Leave_Sect", sect, "Remark", remark ?? string.Empty),
                        2, operatorNo, "批量请假后台作业#" + jobId.ToString(CultureInfo.InvariantCulture));
                result = 0; message = "已写入";
            }
            else
            {
                var p = Exc.LoadPerson(db, personId);
                var rest = p != null && Exc.IsRestDay(p, d);
                result = 1; message = rest ? "休息日跳过" : "已存在同人同日同假种记录或不可写入，跳过";
            }
        }
    }
}
