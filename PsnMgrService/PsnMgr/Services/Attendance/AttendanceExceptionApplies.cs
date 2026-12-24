using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>微信考勤申请审批入口：列表、审批通过（按既有 Admin_KQ_Apply 口径回写 KQ_SupplyTime / KQ_Leave）、驳回。</summary>
    public static class AttendanceExceptionApplies
    {
        private static Dictionary<string, object> MapApply(Dictionary<string, object> r)
        {
            var type = Att.Str(r["Apply_Type"]);
            var targetIds = Att.Str(r["Target_Ids"]);
            var idList = targetIds.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => { int v; return int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : 0; }).Where(v => v > 0).ToList();
            return new Dictionary<string, object>
            {
                { "idKey", Convert.ToInt64(r["ID_KEY"], CultureInfo.InvariantCulture) }, { "applyNo", Att.Str(r["Apply_No"]) },
                { "personId", Att.Int(r["Person_ID"]) }, { "personNo", Att.Str(r["Person_No"]) }, { "personName", Att.Str(r["Person_Name"]) },
                { "applyType", type }, { "applyTypeText", Exc.ApplyTypeText(type) }, { "title", Exc.ApplyTitle(r) }, { "dateRange", Exc.ApplyDateRange(r) },
                { "reason", Att.Str(r["Reason"]) }, { "kindNo", Att.Str(r["Kind_No"]) }, { "kindName", Att.Str(r["Kind_Name"]) },
                { "leaveBgn", Att.Str(r["Leave_Bgn"]) }, { "leaveEnd", Att.Str(r["Leave_End"]) }, { "leaveHour", r["Leave_Hour"] == null ? 0 : Convert.ToDouble(r["Leave_Hour"], CultureInfo.InvariantCulture) },
                { "leaveDays", r["Leave_Days"] == null ? 0 : Att.Int(r["Leave_Days"]) },
                { "supplyDate", Att.Str(r["Supply_Date"]) }, { "supplyTime", Att.Str(r["Supply_Time"]) }, { "supplyClass", Att.Int(r["Supply_Class"]) },
                { "supplyClassText", AttendanceExceptionSupply.ClassText(Att.Int(r["Supply_Class"])) },
                { "appealDate", Att.Str(r["Appeal_Date"]) }, { "appealTime", Att.Str(r["Appeal_Time"]) }, { "appealType", Att.Str(r["Appeal_Type"]) },
                { "status", Att.Int(r["Status"]) }, { "statusText", Exc.StatusText(Att.Int(r["Status"])) },
                { "auditUser", Att.Str(r["Audit_User"]) }, { "auditTime", Exc.ApiDateTime(r["Audit_Time"]) }, { "auditRemark", Att.Str(r["Audit_Remark"]) },
                { "targetTable", Att.Str(r["Target_Table"]) }, { "targetIds", targetIds }, { "targetIdList", idList },
                { "source", Att.Str(r["Source"]) }, { "createTime", Exc.ApiDateTime(r["Create_Time"]) },
            };
        }

        private static string Where(string clause, List<KeyValuePair<string, object>> ps, string name, object value)
        {
            ps.Add(new KeyValuePair<string, object>(name, value));
            return clause + " AND " + name.TrimStart('@');
        }

        public static AttResult List(string kqAccount, int? status, string type, string keyword, string dateBgn, string dateEnd, int page, int pageSize)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Att.RequireAccount(db, kqAccount, false, out ctx);
                if (fail != null) return fail;
                page = Math.Max(1, page); pageSize = Math.Max(1, Math.Min(200, pageSize <= 0 ? 20 : pageSize));
                var rows = db.QueryRows(@"SELECT ID_KEY, Apply_No, Person_ID, Person_No, Person_Name, Apply_Type, Supply_Date, Supply_Time, Supply_Class, Kind_No, Kind_Name,
       Leave_Bgn, Leave_End, Leave_Hour, Leave_Days, Appeal_Date, Appeal_Type, Appeal_Time, Reason, Status, Audit_User, Audit_Time, Audit_Remark,
       Target_Table, Target_Ids, Source, Create_Time
  FROM dbo.WX_KQ_Apply ORDER BY Create_Time DESC, ID_KEY DESC");
                var all = rows.Select(MapApply).ToList();
                var types = (type ?? string.Empty).Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim().ToLowerInvariant()).Where(s => s.Length > 0).ToList();
                var kw = (keyword ?? string.Empty).Trim();
                DateTime dBgn, dEnd; var hasBgn = DateTime.TryParse((dateBgn ?? string.Empty).Trim(), out dBgn); var hasEnd = DateTime.TryParse((dateEnd ?? string.Empty).Trim(), out dEnd);
                all = all.Where(x =>
                    (!status.HasValue || Convert.ToInt32(x["status"]) == status.Value) &&
                    (types.Count == 0 || types.Contains(Convert.ToString(x["applyType"]).ToLowerInvariant())) &&
                    (!hasBgn || string.CompareOrdinal(Convert.ToString(x["createTime"]), dBgn.ToString("yyyy-MM-dd HH:mm:ss")) >= 0) &&
                    (!hasEnd || string.CompareOrdinal(Convert.ToString(x["createTime"]), dEnd.ToString("yyyy-MM-dd 23:59:59")) <= 0) &&
                    (kw.Length == 0 || (Convert.ToString(x["applyNo"]) + " " + Convert.ToString(x["personNo"]) + " " + Convert.ToString(x["personName"]) + " " + Convert.ToString(x["reason"]) + " " + Convert.ToString(x["title"])).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                ).ToList();
                var total = all.Count; var pageRows = all.Skip((page - 1) * pageSize).Take(pageSize).ToList();
                return AttResult.Success(new { items = pageRows, total, page, pageSize, pendingTotal = rows.Count(r => Att.Int(r["Status"]) == 0) });
            }
        }

        public static AttResult Approve(string applyNo, AttApplyAuditRequest req, string kqAccount, string userNo)
        {
            return Audit(applyNo, req, kqAccount, userNo, true);
        }

        public static AttResult Reject(string applyNo, AttApplyAuditRequest req, string kqAccount, string userNo)
        {
            return Audit(applyNo, req, kqAccount, userNo, false);
        }

        private static AttResult Audit(string applyNo, AttApplyAuditRequest req, string kqAccount, string userNo, bool approve)
        {
            var no = (applyNo ?? string.Empty).Trim();
            if (no.Length == 0) return AttResult.Fail(400, Exc.CodeParam, "申请号不能为空");
            var remark = Att.Cut((req == null ? string.Empty : (req.Remark ?? string.Empty)).Trim(), 200);
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                var pre = db.QuerySingleRow("SELECT * FROM dbo.WX_KQ_Apply WHERE Apply_No=@no", SqlSession.P("@no", no));
                if (pre == null) return AttResult.Fail(404, "40401", "申请[" + no + "]不存在");
                var preStatus = Att.Int(pre["Status"]);
                if (preStatus != 0) return AttResult.Fail(409, Exc.CodeApplyState, "申请[" + no + "]已处理（当前状态：" + Exc.StatusText(preStatus) + "），请刷新列表");
                var type = Att.Str(pre["Apply_Type"]);
                var personId = Att.Int(pre["Person_ID"]);
                var targetTable = string.Empty; var targetIds = new List<int>(); DateTime? calcBgn = null; DateTime? calcEnd = null;

                // 账套日期门禁（在事务前先给出可读错误）
                if (approve)
                {
                    if (type == "resign" || type == "appeal")
                    {
                        DateTime d;
                        var raw = type == "resign" ? Att.Str(pre["Supply_Date"]) : Att.Str(pre["Appeal_Date"]);
                        if (!Att.IsDate(raw, out d)) return AttResult.Fail(400, Exc.CodeParam, "申请日期不正确，无法回写考勤");
                        if (!Exc.InAccountForSupply(ctx, d)) return AttResult.Fail(409, Exc.CodeDate, "申请日期[" + raw + "]不在当前账套可回写区间，请切换至对应账套后再审批");
                        calcBgn = calcEnd = d;
                    }
                    else if (type == "leave")
                    {
                        DateTime b, e; string tmp;
                        if (!Exc.TryParseMinute(Att.Str(pre["Leave_Bgn"]), out b, out tmp) || !Exc.TryParseMinute(Att.Str(pre["Leave_End"]), out e, out tmp) || e <= b)
                            return AttResult.Fail(400, Exc.CodeParam, "请假时间段不正确，无法回写考勤");
                        var cursor = b; var guard = 0;
                        while (cursor < e && guard++ < 400)
                        {
                            var segEnd = cursor.Date.AddDays(1) < e ? cursor.Date.AddDays(1) : e;
                            if (!Exc.InAccount(ctx, cursor.Date))
                                return AttResult.Fail(409, Exc.CodeDate, "请假申请的日期[" + Att.DateText(cursor.Date) + "]不在当前账套可回写区间，请切换至对应账套后再审批");
                            cursor = segEnd;
                        }
                        if (guard == 0) return AttResult.Fail(400, Exc.CodeParam, "请假时间段不正确，无法回写考勤");
                        calcBgn = b.Date; calcEnd = e.Date;
                    }
                    else return AttResult.Fail(400, Exc.CodeParam, "未知的申请类型：" + type);
                }

                var lockRes = "KQ.Exception.Person." + personId.ToString(CultureInfo.InvariantCulture);
                if (!Att.TryAppLock(db, lockRes, 3000)) return AttResult.Fail(409, Exc.CodeApplyState, "该人员的申请正在被处理，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var apply = db.QuerySingleRow("SELECT * FROM dbo.WX_KQ_Apply WITH (UPDLOCK, ROWLOCK) WHERE Apply_No=@no", SqlSession.P("@no", no));
                        if (apply == null) { db.Rollback(); return AttResult.Fail(404, "40401", "申请不存在"); }
                        if (Att.Int(apply["Status"]) != 0)
                        {
                            var st = Att.Int(apply["Status"]); db.Rollback();
                            return AttResult.Fail(409, Exc.CodeApplyState, "申请[" + no + "]已处理（当前状态：" + Exc.StatusText(st) + "），请刷新列表");
                        }
                        if (approve)
                        {
                            if (type == "resign" || type == "appeal")
                            {
                                DateTime d; string time;
                                if (type == "resign") { d = DateTime.ParseExact(Att.Str(apply["Supply_Date"]), "yyyy-MM-dd", CultureInfo.InvariantCulture); time = Att.Str(apply["Supply_Time"]); }
                                else
                                {
                                    d = DateTime.ParseExact(Att.Str(apply["Appeal_Date"]), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                                    time = Att.Str(apply["Appeal_Time"]);
                                    if (string.IsNullOrWhiteSpace(time)) time = Att.Str(apply["Appeal_Type"]).Contains("早退") ? "17:30" : "08:30";
                                    if (Att.Str(apply["Appeal_Type"]).Contains("早退")) time = "17:30";
                                }
                                if (string.IsNullOrWhiteSpace(time)) time = Att.Int(apply["Supply_Class"], 1) == 2 ? "17:30" : "08:30";
                                if (time.Length > 5) time = time.Substring(0, 5);
                                short cls = (short)Att.Int(apply["Supply_Class"], type == "appeal" ? 0 : 1);
                                if (type == "appeal")
                                {
                                    if (cls == 0) cls = (short)(string.CompareOrdinal(time, "12:00") < 0 ? 1 : 2);
                                    if (Att.Str(apply["Appeal_Type"]).Contains("早退")) cls = 2;
                                }
                                else if (cls != 1 && cls != 2) cls = 1;
                                var ds = Att.DateText(d);
                                var dup = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_SupplyTime WHERE Person_ID=@p AND Supply_Date=@d AND Supply_Class=@c",
                                    SqlSession.P("@p", personId), SqlSession.P("@d", ds), SqlSession.P("@c", cls));
                                if (dup > 0)
                                {
                                    db.Rollback();
                                    return AttResult.Fail(409, Exc.CodeSupplyDup, "该人员 " + ds + " 已存在同一类别（" + AttendanceExceptionSupply.ClassText(cls) + "）的补签记录，无需重复回写；请核对后驳回或撤回申请");
                                }
                                var reason = Att.Str(apply["Reason"]).Trim();
                                if (reason.Length == 0) reason = type == "appeal" ? "考勤异常申诉补签" : "微信补签";
                                reason = Att.Cut(reason, 40);
                                var id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_SupplyTime(Person_ID, Supply_Date, Supply_Time, Supply_Reason, Supply_Class, Remark, User_No, Update_Date)
VALUES (@p, @d, @t, @sr, @c, @rm, 'WECHAT', GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                                    SqlSession.P("@p", personId), SqlSession.P("@d", ds), SqlSession.P("@t", time), SqlSession.P("@sr", reason), SqlSession.P("@c", cls),
                                    SqlSession.P("@rm", type == "appeal" ? "微信申诉补签" : "微信补签")), CultureInfo.InvariantCulture);
                                targetTable = Exc.TableSupply; targetIds.Add(id);
                                Exc.WriteLog(db, Exc.TableSupply, id, 4, "*", null,
                                    Exc.Snap("Person_ID", personId, "Supply_Date", ds, "Supply_Time", time, "Supply_Class", cls, "Supply_Reason", reason, "Remark", type == "appeal" ? "微信申诉补签" : "微信补签", "User_No", "WECHAT"),
                                    3, userNo, "微信申请审批回写 " + no);
                            }
                            else if (type == "leave")
                            {
                                DateTime b, e; string tmp;
                                Exc.TryParseMinute(Att.Str(apply["Leave_Bgn"]), out b, out tmp);
                                Exc.TryParseMinute(Att.Str(apply["Leave_End"]), out e, out tmp);
                                var cursor = b; var guard = 0;
                                while (cursor < e && guard++ < 400)
                                {
                                    var segEnd = cursor.Date.AddDays(1) < e ? cursor.Date.AddDays(1) : e;
                                    var hours = Math.Round((segEnd - cursor).TotalHours, 2);
                                    if (hours <= 0) break;
                                    var ds = Att.DateText(cursor.Date);
                                    var bgnText = cursor.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                                    var endText = segEnd.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                                    var isOut = b.Date != e.Date;
                                    var leaveRemark = ("请假 " + no);
                                    if (leaveRemark.Length > 100) leaveRemark = leaveRemark.Substring(0, 100);
                                    var id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_Leave(Person_ID, Kind_No, Leave_Date, Leave_TimeBgn, Leave_TimeEnd, Leave_Hour, IsOutLeave, Remark, User_No, Update_Date)
VALUES (@p, @k, @d, @b, @e, @h, @o, @rm, 'WECHAT', GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                                        SqlSession.P("@p", personId), SqlSession.P("@k", string.IsNullOrEmpty(Att.Str(apply["Kind_No"])) ? null : Att.Str(apply["Kind_No"])),
                                        SqlSession.P("@d", ds), SqlSession.P("@b", bgnText), SqlSession.P("@e", endText), SqlSession.P("@h", (float)hours), SqlSession.P("@o", isOut ? 1 : 0), SqlSession.P("@rm", leaveRemark)), CultureInfo.InvariantCulture);
                                    targetIds.Add(id);
                                    Exc.WriteLog(db, Exc.TableLeave, id, 4, "*", null,
                                        Exc.Snap("Person_ID", personId, "Kind_No", Att.Str(apply["Kind_No"]), "Leave_Date", ds, "Leave_TimeBgn", bgnText, "Leave_TimeEnd", endText, "Leave_Hour", Exc.Round2(hours), "IsOutLeave", isOut, "Remark", leaveRemark, "User_No", "WECHAT"),
                                        3, userNo, "微信请假申请审批回写 " + no + "（按天拆分）");
                                    cursor = segEnd;
                                }
                                if (targetIds.Count == 0) { db.Rollback(); return AttResult.Fail(400, Exc.CodeParam, "请假时间不足一天内的有效时段，无法回写考勤"); }
                                targetTable = Exc.TableLeave;
                            }
                        }

                        var newStatus = approve ? 1 : 2;
                        var upSql = approve
                            ? "UPDATE dbo.WX_KQ_Apply SET Status=1, Audit_User=@u, Audit_Time=GETDATE(), Audit_Remark=@r, Target_Table=@t, Target_Ids=@ids WHERE Apply_No=@no AND Status=0"
                            : "UPDATE dbo.WX_KQ_Apply SET Status=2, Audit_User=@u, Audit_Time=GETDATE(), Audit_Remark=@r WHERE Apply_No=@no AND Status=0";
                        int up;
                        if (approve)
                            up = db.Exec(upSql, SqlSession.P("@u", Att.Cut(userNo, 100)), SqlSession.P("@r", remark.Length == 0 ? null : remark), SqlSession.P("@t", targetTable),
                                SqlSession.P("@ids", string.Join(",", targetIds)), SqlSession.P("@no", no));
                        else
                            up = db.Exec(upSql, SqlSession.P("@u", Att.Cut(userNo, 100)), SqlSession.P("@r", remark.Length == 0 ? null : remark), SqlSession.P("@no", no));
                        if (up != 1) throw new InvalidOperationException("更新申请状态影响行数为 " + up);

                        if (Exc.TableExists(db, "WX_Message"))
                        {
                            var title = approve ? "考勤申请已通过" : "考勤申请已驳回";
                            var content = "您提交的" + Exc.ApplyTypeText(type) + "（" + Exc.ApplyDateRange(apply) + "）" + (approve ? "已通过，考勤记录已更新" : "已被驳回") + (remark.Length == 0 ? "。" : "。审批意见：" + remark);
                            if (content.Length > 500) content = content.Substring(0, 500);
                            db.Exec("INSERT INTO dbo.WX_Message(Person_ID, Msg_Type, Title, Content, Is_Read, Create_Time) VALUES (@p, 'attendance', @t, @c, 0, GETDATE())",
                                SqlSession.P("@p", personId), SqlSession.P("@t", title), SqlSession.P("@c", content));
                        }
                        Att.Audit(db, userNo, "exception", approve ? "apply-approve" : "apply-reject", "WX_KQ_Apply", no,
                            "Status=0", "Status=" + newStatus + (approve ? " target=" + targetTable + " ids=" + string.Join(",", targetIds) : string.Empty),
                            (approve ? "审批通过微信" : "审批驳回微信") + Exc.ApplyTypeText(type) + "申请" + (remark.Length > 0 ? "：" + remark : string.Empty));
                        db.Commit();

                        var needRecalc = approve && calcBgn.HasValue && Exc.NeedRecalc(db, personId, calcBgn.Value);
                        var recalc = approve ? Exc.RecalcText(needRecalc) : null;
                        return AttResult.Success(new
                        {
                            applyNo = no, approved = approve, status = newStatus, statusText = Exc.StatusText(newStatus), targetTable, targetIds = string.Join(",", targetIds), targetIdList = targetIds,
                            needRecalc, warning = recalc, message = approve ? "审批通过，已回写考勤单据" + (targetIds.Count > 1 ? "（" + targetIds.Count + " 条）" : string.Empty) : "申请已驳回",
                        }, recalc, approve ? "审批通过" : "已驳回");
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
    }
}
