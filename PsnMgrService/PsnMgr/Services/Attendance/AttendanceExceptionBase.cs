using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>考勤异常处理公共层：账套写入门禁、审核状态、解锁令牌、来源/微信申请关联、人员与部门校验、单据日志。</summary>
    public static class Exc
    {
        public const string TableLeave = "KQ_Leave";
        public const string TableAdjustClass = "KQ_AdjustClass";
        public const string TableAdjustRest = "KQ_AdjustRest";
        public const string TableOvertime = "KQ_Overtime";
        public const string TableSupply = "KQ_SupplyTime";
        public const string TableFill = "KQ_FillAttend";

        public const string CodeDate = "40961";
        public const string CodeKind = "40962";
        public const string CodeLeaveDup = "40963";
        public const string CodeAudited = "40964";
        public const string CodeShift = "40965";
        public const string CodeRestDup = "40966";
        public const string CodeOvertimeDup = "40967";
        public const string CodeSupplyDup = "40968";
        public const string CodeFillDup = "40969";
        public const string CodeBatchConflict = "40970";
        public const string CodeBatchParam = "40971";
        public const string CodeApplyState = "40972";
        public const string CodeParam = "40001";
        public const string CodeConfirm = "40003";

        public static readonly string[] BillTables = { TableLeave, TableAdjustClass, TableAdjustRest, TableOvertime, TableSupply, TableFill };

        public static bool IsBillTable(string table)
        {
            return !string.IsNullOrEmpty(table) && BillTables.Contains(table, StringComparer.OrdinalIgnoreCase);
        }

        public static string NormalizeTable(string table)
        {
            if (string.IsNullOrWhiteSpace(table)) return string.Empty;
            var hit = BillTables.FirstOrDefault(t => string.Equals(t, table.Trim(), StringComparison.OrdinalIgnoreCase));
            return hit ?? string.Empty;
        }

        public class AuditEnv
        {
            public bool Enabled { get; set; }
            public bool Degraded { get; set; }
            public string Warning { get; set; }
        }

        public class PersonCtx
        {
            public int PersonId { get; set; }
            public string PersonNo { get; set; }
            public string PersonName { get; set; }
            public int DeptId { get; set; }
            public string DeptName { get; set; }
            public string CardNo { get; set; }
            public int PersonState { get; set; }
            public string ClassNo { get; set; }
            public int RestMode { get; set; }
            public string RestDays { get; set; }
            public bool Exists { get; set; }
            public bool Active { get { return Exists && PersonState == 0; } }
        }

        /* ==================== 账套与日期 ==================== */

        public static AttResult RequireWriteAccount(SqlSession db, string header, out AttAccountCtx ctx)
        {
            var fail = Att.RequireAccount(db, header, true, out ctx);
            if (fail != null) return fail;
            try
            {
                if (db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqAccountOp WHERE Result=2") > 0)
                {
                    ctx = null;
                    return AttResult.Fail(409, Att.CodeAccountState, "账套结转/转入作业进行中，暂不允许登记或修改考勤异常单据，请稍后重试");
                }
            }
            catch
            {
                // 基础设置脚本尚未执行时忽略作业检查
            }
            return null;
        }

        public static bool InAccount(AttAccountCtx account, DateTime date)
        {
            if (account == null) return false;
            var text = Att.DateText(date);
            if (string.IsNullOrEmpty(account.DateBgn) || string.CompareOrdinal(text, account.DateBgn) < 0) return false;
            if (!string.IsNullOrEmpty(account.DateEnd) && string.CompareOrdinal(text, account.DateEnd) > 0) return false;
            return true;
        }

        /// <summary>增补刷卡：允许早于账套起始日 1 天（跨天班次凌晨补卡，与 CS 结转减一天口径一致），不得晚于账套结束日。</summary>
        public static bool InAccountForSupply(AttAccountCtx account, DateTime date)
        {
            if (account == null) return false;
            DateTime bgn;
            if (!Att.IsDate(account.DateBgn, out bgn)) return false;
            var text = Att.DateText(date);
            if (string.CompareOrdinal(text, Att.DateText(bgn.AddDays(-1))) < 0) return false;
            if (!string.IsNullOrEmpty(account.DateEnd) && string.CompareOrdinal(text, account.DateEnd) > 0) return false;
            return true;
        }

        public static DateTime? AccountStart(AttAccountCtx account)
        {
            DateTime d;
            if (account != null && Att.IsDate(account.DateBgn, out d)) return d;
            return null;
        }

        public static DateTime? AccountEnd(AttAccountCtx account)
        {
            DateTime d;
            if (account != null && !string.IsNullOrEmpty(account.DateEnd) && Att.IsDate(account.DateEnd, out d)) return d;
            return null;
        }

        public static AttResult ValidateDate(string raw, AttAccountCtx account, string fieldLabel, bool supplyRule = false)
        {
            DateTime d;
            if (!Att.IsDate((raw ?? string.Empty).Trim(), out d))
                return AttResult.Fail(400, CodeParam, fieldLabel + "格式应为 yyyy-MM-dd");
            if (supplyRule ? !InAccountForSupply(account, d) : !InAccount(account, d))
            {
                var range = account == null ? "" : "（当前账套区间 " + account.DateBgn + " ~ " + (string.IsNullOrEmpty(account.DateEnd) ? "未结转" : account.DateEnd) + "）";
                return AttResult.Fail(409, CodeDate, fieldLabel + "[" + Att.DateText(d) + "]不在当前账套可登记区间" + range + (supplyRule ? "，补卡最多可提前至账套起始日前 1 天" : ""));
            }
            return null;
        }

        public static DateTime? ParseDateText(string raw)
        {
            DateTime d;
            return Att.IsDate((raw ?? string.Empty).Trim(), out d) ? (DateTime?)d : null;
        }

        /// <summary>解析 yyyy-MM-dd HH:mm[:ss]（兼容 ISO 的 T 分隔），输出统一 19 位格式。</summary>
        public static bool TryParseMinute(string raw, out DateTime value, out string normalized)
        {
            value = DateTime.MinValue; normalized = null;
            var s = (raw ?? string.Empty).Trim().Replace('T', ' ');
            if (s.Length == 0) return false;
            string[] formats = { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd H:mm:ss", "yyyy-MM-dd H:mm" };
            if (!DateTime.TryParseExact(s, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out value)) return false;
            normalized = value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            return true;
        }

        public static string DateText(DateTime? d)
        {
            return d.HasValue ? d.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null;
        }

        public static string ApiDateTime(object value)
        {
            if (value == null || value == DBNull.Value) return null;
            try { return Convert.ToDateTime(value, CultureInfo.InvariantCulture).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture); }
            catch { return Att.Str(value); }
        }

        public static string MergeWarnings(params string[] warnings)
        {
            var list = warnings == null ? new List<string>() : warnings.Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w.Trim()).Distinct().ToList();
            return list.Count == 0 ? null : string.Join("；", list);
        }

        /* ==================== 审核状态 / 解锁 ==================== */

        public static bool TableExists(SqlSession db, string table)
        {
            try { return db.ScalarInt("SELECT CASE WHEN OBJECT_ID(@t, 'U') IS NULL THEN 0 ELSE 1 END", SqlSession.P("@t", "dbo." + table)) > 0; }
            catch { return false; }
        }

        public static AuditEnv LoadAuditEnv(SqlSession db)
        {
            var env = new AuditEnv();
            var raw = string.Empty;
            try
            {
                var v = db.Scalar("SELECT TOP 1 Param_Value FROM dbo.KQ_SysParam WHERE Param_Code='Is_Auditing' ORDER BY Param_ID DESC");
                raw = Att.Trim(v);
            }
            catch { raw = "0"; }
            env.Enabled = raw == "1" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
            if (!env.Enabled) return env;
            if (!TableExists(db, "AD_Auditing"))
            {
                env.Enabled = false;
                env.Degraded = true;
                env.Warning = "已启用审核流程(Is_Auditing=1)，但当前数据库不存在 AD_Auditing 表，已降级为未启用审核，不阻断业务";
            }
            return env;
        }

        public static bool IsAudited(SqlSession db, string table, int id)
        {
            if (id <= 0 || !IsBillTable(table)) return false;
            try
            {
                return db.ScalarInt("SELECT COUNT(1) FROM dbo.AD_Auditing WHERE Bill_TableName=@t AND BillIDKEY=@id AND ADState='11111111'",
                    SqlSession.P("@t", table), SqlSession.P("@id", id)) > 0;
            }
            catch { return false; }
        }

        public static HashSet<int> LoadAuditedIds(SqlSession db, string table, IEnumerable<int> ids)
        {
            var set = new HashSet<int>();
            var list = (ids ?? Enumerable.Empty<int>()).Where(i => i > 0).Distinct().ToList();
            if (list.Count == 0 || !IsBillTable(table)) return set;
            try
            {
                var inSql = string.Join(",", list);
                var rows = db.QueryRows("SELECT DISTINCT BillIDKEY FROM dbo.AD_Auditing WHERE Bill_TableName=@t AND ADState='11111111' AND BillIDKEY IN (" + inSql + ")",
                    SqlSession.P("@t", table));
                foreach (var r in rows) set.Add(Att.Int(r["BillIDKEY"]));
            }
            catch { /* 查询失败按未审核降级，不阻断列表 */ }
            return set;
        }

        /// <summary>已审核单据写入门禁：未审核直接放行；已审核必须携带 10 分钟内、绑定单据与操作员且未使用过的解锁令牌。</summary>
        public static AttResult CheckAuditedWrite(SqlSession db, AuditEnv env, string table, int id, string unlockToken, string userNo, out long tokenLogId)
        {
            tokenLogId = 0;
            if (env == null || !env.Enabled || id <= 0) return null;
            if (!IsAudited(db, table, id)) return null;
            if (string.IsNullOrWhiteSpace(unlockToken))
                return AttResult.Fail(409, CodeAudited, "单据已审核，禁止修改或删除；如需更正，请由具备解锁权限的管理员先执行“解锁”并填写原因");
            var found = db.Scalar("SELECT TOP 1 ID_KEY FROM dbo.BS_KqExceptionLog WHERE Bill_Table=@t AND Bill_ID=@id AND Action=5 AND Field_List='unlockToken' AND New_Value=@tok AND Operator=@u AND Op_Time >= DATEADD(MINUTE,-10,GETDATE()) ORDER BY ID_KEY DESC",
                SqlSession.P("@t", table), SqlSession.P("@id", id), SqlSession.P("@tok", unlockToken.Trim()), SqlSession.P("@u", Att.Cut(userNo ?? string.Empty, 20)));
            if (found == null)
                return AttResult.Fail(409, CodeAudited, "解锁令牌无效、已使用或已过期（有效期 10 分钟），请重新申请解锁");
            tokenLogId = Convert.ToInt64(found, CultureInfo.InvariantCulture);
            return null;
        }

        public static void ConsumeUnlockToken(SqlSession db, long tokenLogId, string userNo)
        {
            if (tokenLogId <= 0) return;
            var affected = db.Exec("UPDATE dbo.BS_KqExceptionLog SET Field_List='unlockToken:used', Remark=LEFT(ISNULL(Remark,'') + @s, 200) WHERE ID_KEY=@id AND Field_List='unlockToken'",
                SqlSession.P("@s", " [已使用 " + Att.DateText(DateTime.Now)), SqlSession.P("@id", tokenLogId));
            if (affected != 1) throw new InvalidOperationException("解锁令牌已被使用，请重新解锁后再保存");
        }

        public static AttResult Unlock(string table, int id, AttUnlockRequest req, string userNo)
        {
            var realTable = NormalizeTable(table);
            if (realTable.Length == 0) return AttResult.Fail(404, "40401", "不支持的单据表");
            var reason = Att.Trim(req == null ? null : req.Reason);
            if (reason.Length == 0) return AttResult.Fail(400, CodeParam, "解锁原因必填");
            if (Att.DbLen(reason) > 120) return AttResult.Fail(400, CodeParam, "解锁原因不能超过 120 字节");
            using (var db = SqlAccess.Open())
            {
                var env = LoadAuditEnv(db);
                if (!env.Enabled)
                    return AttResult.Fail(409, CodeAudited, env.Degraded ? "审核状态不可用，当前已降级为未启用审核，无需解锁" : "当前未启用审核流程，无需解锁");
                var row = db.QuerySingleRow("SELECT ID_KEY FROM dbo." + realTable + " WHERE ID_KEY=@id", SqlSession.P("@id", id));
                if (row == null) return AttResult.Fail(404, "40401", "单据不存在或已被删除");
                if (!IsAudited(db, realTable, id))
                    return AttResult.Fail(409, CodeAudited, "该单据未处于已审核状态，无需解锁");
                if (string.Equals(Att.Config(db, "Kq.Exception.AllowUnlock", "1"), "0", StringComparison.OrdinalIgnoreCase))
                    return AttResult.Fail(403, "40301", "当前配置不允许解锁已审核单据（Kq.Exception.AllowUnlock=0）");

                var token = Guid.NewGuid().ToString("N");
                var expires = DateTime.Now.AddMinutes(10);
                var remark = Att.Cut(reason + " | exp=" + expires.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), 200);
                var logId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqExceptionLog(Bill_Table, Bill_ID, Action, Field_List, Old_Value, New_Value, Source, Operator, Op_Time, Remark)
VALUES (@t, @id, 5, 'unlockToken', @old, @new, 2, @u, GETDATE(), @r); SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                    SqlSession.P("@t", realTable), SqlSession.P("@id", id), SqlSession.P("@old", realTable + ":" + id),
                    SqlSession.P("@new", token), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@r", remark)), CultureInfo.InvariantCulture);
                Att.Audit(db, userNo, "exception", "unlock", realTable, id.ToString(CultureInfo.InvariantCulture),
                    "audited", "unlocked until " + expires.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), "解锁已审核单据：" + reason);
                return AttResult.Success(new
                {
                    logId = logId, unlockToken = token, expiresAt = expires.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    billTable = realTable, billId = id, @operator = userNo, reason = reason,
                    message = "已授权解锁本单据一次，有效期 10 分钟；保存或删除成功后令牌立即失效",
                });
            }
        }

        /* ==================== 人员 / 部门 / 班次 ==================== */

        public static List<Dictionary<string, object>> LoadDepartments(SqlSession db)
        {
            var rows = db.QueryRows("SELECT Dept_ID AS DeptId, Dept_Name AS DeptName, Dept_No AS DeptNo, BS_Parent_ID AS ParentId FROM dbo.ST_Department ORDER BY Dept_ID");
            var byNo = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows)
            {
                var no = Att.Trim(r["DeptNo"]);
                if (no.Length > 0 && !byNo.ContainsKey(no)) byNo[no] = r;
            }
            foreach (var r in rows)
            {
                var no = Att.Trim(r["DeptNo"]);
                if (no.Length <= 2) continue;
                var parentNo = no.Substring(0, no.Length - 2);
                Dictionary<string, object> parent;
                if (byNo.TryGetValue(parentNo, out parent) && Att.Int(parent["DeptId"]) != Att.Int(r["DeptId"]))
                    r["ParentId"] = parent["DeptId"];
            }
            return rows;
        }

        public static HashSet<int> DeptWithChildren(SqlSession db, int? deptId)
        {
            if (!deptId.HasValue || deptId.Value <= 0)
                return new HashSet<int>(db.QueryRows("SELECT Dept_ID FROM dbo.ST_Department").Select(r => Att.Int(r["Dept_ID"])));
            return Att.DeptSubtreeSet(db, new[] { deptId.Value });
        }

        /// <summary>列表可见部门集合：返回 null 表示不受限（管理员且未选部门）；返回空集合表示无权查看。</summary>
        public static HashSet<int> ListScopeDepts(SqlSession db, string userNo, int? deptId)
        {
            bool unrestricted;
            var allowed = Att.AllowedDeptIds(db, userNo, out unrestricted);
            var wanted = DeptWithChildren(db, deptId);
            if (unrestricted) return deptId.HasValue && deptId.Value > 0 ? wanted : null;
            if (deptId.HasValue && deptId.Value > 0) wanted.IntersectWith(allowed);
            else wanted = allowed;
            return wanted;
        }

        public static PersonCtx LoadPerson(SqlSession db, int personId)
        {
            if (personId <= 0) return null;
            var r = db.QuerySingleRow(@"
SELECT sp.Person_ID AS PersonId, sp.Person_No AS PersonNo, sp.Person_Name AS PersonName, sp.Dept_ID AS DeptId,
       ISNULL(d.Dept_Name, '') AS DeptName, ISNULL(sp.Card_No, '') AS CardNo,
       ISNULL(kp.Person_State, 2) AS PersonState, ISNULL(kp.Class_No, '') AS ClassNo,
       ISNULL(kp.Rest_Mode, 1) AS RestMode, ISNULL(kp.Rest_Days, '') AS RestDays
  FROM dbo.ST_Person sp
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID = sp.Dept_ID
  LEFT JOIN dbo.KQ_Person kp ON kp.Person_ID = sp.Person_ID
 WHERE sp.Person_ID = @id", SqlSession.P("@id", personId));
            if (r == null) return null;
            return new PersonCtx
            {
                PersonId = Att.Int(r["PersonId"]), PersonNo = Att.Str(r["PersonNo"]), PersonName = Att.Str(r["PersonName"]),
                DeptId = Att.Int(r["DeptId"]), DeptName = Att.Str(r["DeptName"]), CardNo = Att.Str(r["CardNo"]),
                PersonState = Att.Int(r["PersonState"], 2), ClassNo = Att.Str(r["ClassNo"]),
                RestMode = Att.Int(r["RestMode"], 1), RestDays = Att.Str(r["RestDays"]), Exists = true,
            };
        }

        public static AttResult ValidatePerson(SqlSession db, int personId, string userNo, out PersonCtx person)
        {
            person = LoadPerson(db, personId);
            if (personId <= 0) return AttResult.Fail(400, Att.CodePerson, "请选择人员");
            if (person == null) return AttResult.Fail(409, Att.CodePerson, "人员[" + personId + "]不存在，不能登记考勤异常单据");
            if (person.PersonState != 0) return AttResult.Fail(409, Att.CodePerson, "人员[" + person.PersonNo + " " + person.PersonName + "]已停用或未纳入考勤，不能登记考勤异常单据");
            bool unrestricted;
            var allowed = Att.AllowedDeptIds(db, userNo, out unrestricted);
            if (!unrestricted && !allowed.Contains(person.DeptId))
                return AttResult.Fail(403, Att.CodeOutOfScope, "人员[" + person.PersonName + "]不在您的部门数据范围内");
            return null;
        }

        public static bool IsRestDay(PersonCtx person, DateTime date)
        {
            if (person == null) return false;
            var raw = (person.RestDays ?? string.Empty).Trim();
            if (raw.Length == 0) return false;
            if (person.RestMode == 1)
            {
                var w = (int)date.DayOfWeek == 0 ? 7 : (int)date.DayOfWeek;
                var tokens = raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
                return tokens.Contains(w.ToString(CultureInfo.InvariantCulture));
            }
            if (person.RestMode == 2)
            {
                var dd = date.Day.ToString("00", CultureInfo.InvariantCulture);
                return raw.IndexOf(dd, StringComparison.Ordinal) >= 0;
            }
            return false;
        }

        public static List<Dictionary<string, object>> LoadClasses(SqlSession db)
        {
            return db.QueryRows("SELECT Class_Type AS ClassType, Class_No AS ClassNo, Class_Name AS ClassName FROM dbo.V_KQClassInfo ORDER BY Class_Type, Class_No");
        }

        public static bool ClassExists(SqlSession db, string classNo)
        {
            if (string.IsNullOrWhiteSpace(classNo)) return false;
            return db.ScalarInt("SELECT COUNT(1) FROM dbo.V_KQClassInfo WHERE Class_No=@c", SqlSession.P("@c", classNo.Trim())) > 0;
        }

        public static string ClassName(SqlSession db, string classNo)
        {
            if (string.IsNullOrWhiteSpace(classNo)) return string.Empty;
            return Att.Trim(db.Scalar("SELECT TOP 1 Class_Name FROM dbo.V_KQClassInfo WHERE Class_No=@c", SqlSession.P("@c", classNo.Trim())));
        }

        public static string ClassType(SqlSession db, string classNo)
        {
            if (string.IsNullOrWhiteSpace(classNo)) return string.Empty;
            return Att.Trim(db.Scalar("SELECT TOP 1 Class_Type FROM dbo.V_KQClassInfo WHERE Class_No=@c", SqlSession.P("@c", classNo.Trim())));
        }

        /// <summary>班次调整优先：当日调整班次 → 人员排班（组合班次取当日日历）→ 原班次。</summary>
        public static string EffectiveClassNo(SqlSession db, int personId, string baseClassNo, string dateText, bool includeAdjust)
        {
            var cls = baseClassNo ?? string.Empty;
            if (!string.IsNullOrEmpty(cls) && ClassType(db, cls) == "D")
            {
                var day = db.Scalar("SELECT TOP 1 Day_ClassNo FROM dbo.KQ_DefineClassSub WHERE Class_No=@c AND Worktime_Date=@d", SqlSession.P("@c", cls), SqlSession.P("@d", dateText));
                if (!string.IsNullOrWhiteSpace(Att.Str(day))) cls = Att.Str(day).Trim();
            }
            if (includeAdjust)
            {
                var adj = db.Scalar("SELECT TOP 1 Class_No FROM dbo.KQ_AdjustClass WHERE Person_ID=@p AND Adjust_Date=@d", SqlSession.P("@p", personId), SqlSession.P("@d", dateText));
                if (!string.IsNullOrWhiteSpace(Att.Str(adj))) cls = Att.Str(adj).Trim();
            }
            return cls;
        }

        public static int SectionCount(SqlSession db, string classNo)
        {
            if (string.IsNullOrWhiteSpace(classNo)) return 0;
            if (ClassType(db, classNo) != "A") return 0;
            var r = db.QuerySingleRow("SELECT Sect1_InTime, Sect2_InTime, Sect3_InTime, Sect4_InTime, Sect5_InTime FROM dbo.KQ_Class WHERE Class_No=@c", SqlSession.P("@c", classNo));
            if (r == null) return 0;
            var n = 0;
            for (var i = 1; i <= 5; i++)
                if (!string.IsNullOrWhiteSpace(Att.Str(r["Sect" + i + "_InTime"]))) n++;
            return n;
        }

        public static bool NeedRecalc(SqlSession db, int personId, DateTime date)
        {
            try
            {
                var d = Att.DateText(date);
                return db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Daily WHERE Person_ID=@p AND Worktime_Date >= @d", SqlSession.P("@p", personId), SqlSession.P("@d", d)) > 0;
            }
            catch { return false; }
        }

        public static string RecalcText(bool needRecalc)
        {
            return needRecalc ? "已保存，需重算该日期及之后的每日考勤后生效（BS 不自动重算）" : null;
        }

        /* ==================== 来源 / 微信申请 ==================== */

        public static string StatusText(int status)
        {
            switch (status)
            {
                case 0: return "待审批";
                case 1: return "已通过";
                case 2: return "已驳回";
                case 3: return "已撤回";
                default: return "未知";
            }
        }

        public static string ApplyTypeText(string type)
        {
            if (type == "resign") return "补签";
            if (type == "leave") return "请假";
            if (type == "appeal") return "申诉";
            return string.IsNullOrEmpty(type) ? "申请" : type;
        }

        public static Dictionary<string, object> ApplySummary(Dictionary<string, object> r)
        {
            if (r == null) return null;
            var type = Att.Str(r["Apply_Type"]);
            return new Dictionary<string, object>
            {
                { "applyNo", Att.Str(r["Apply_No"]) },
                { "applyType", type },
                { "applyTypeText", ApplyTypeText(type) },
                { "status", Att.Int(r["Status"]) },
                { "statusText", StatusText(Att.Int(r["Status"])) },
                { "source", Att.Str(r["Source"]) },
                { "appealType", r.ContainsKey("Appeal_Type") ? Att.Str(r["Appeal_Type"]) : string.Empty },
                { "reason", r.ContainsKey("Reason") ? Att.Str(r["Reason"]) : string.Empty },
                { "auditUser", r.ContainsKey("Audit_User") ? Att.Str(r["Audit_User"]) : string.Empty },
                { "auditTime", r.ContainsKey("Audit_Time") ? ApiDateTime(r["Audit_Time"]) : null },
                { "targetTable", r.ContainsKey("Target_Table") ? Att.Str(r["Target_Table"]) : string.Empty },
                { "targetIds", r.ContainsKey("Target_Ids") ? Att.Str(r["Target_Ids"]) : string.Empty },
                { "auditRemark", r.ContainsKey("Audit_Remark") ? Att.Str(r["Audit_Remark"]) : string.Empty },
            };
        }

        /// <summary>读取某单据表已通过申请的 Target_Ids 映射（主键 -> 申请摘要）。</summary>
        public static Dictionary<int, Dictionary<string, object>> LoadSourceApplies(SqlSession db, string table)
        {
            var map = new Dictionary<int, Dictionary<string, object>>();
            try
            {
                var rows = db.QueryRows(@"SELECT ID_KEY, Apply_No, Apply_Type, Status, Source, Appeal_Type, Reason, Audit_User, Audit_Time, Target_Table, Target_Ids, Audit_Remark
  FROM dbo.WX_KQ_Apply WHERE Target_Table=@t AND Target_Ids IS NOT NULL AND LTRIM(RTRIM(Target_Ids))<>'' AND Status=1 ORDER BY ID_KEY DESC", SqlSession.P("@t", table));
                foreach (var r in rows)
                {
                    foreach (var part in Att.Str(r["Target_Ids"]).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        int id;
                        if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out id) && id > 0 && !map.ContainsKey(id))
                            map[id] = ApplySummary(r);
                    }
                }
            }
            catch { /* 微信申请表不存在时不影响列表 */ }
            return map;
        }

        public static string SourceText(string source, string table, Dictionary<string, object> apply, string remark)
        {
            if (source == "WECHAT")
            {
                if (table == TableSupply)
                {
                    var appeal = (apply != null && Att.Str(apply["applyType"]) == "appeal") || (remark ?? string.Empty).Contains("申诉");
                    return appeal ? "微信申诉" : "微信补签";
                }
                if (table == TableLeave) return "微信请假";
                return "微信";
            }
            return source == "BS" ? "BS" : "CS";
        }

        public static bool MatchesSource(string rowSource, string filter)
        {
            var f = (filter ?? string.Empty).Trim().ToUpperInvariant();
            if (f.Length == 0) return true;
            if (f == "WECHAT" || f == "WX" || f == "微信") return rowSource == "WECHAT";
            if (f == "CS") return rowSource == "CS";
            if (f == "BS") return rowSource == "BS";
            return true;
        }

        public static string ApplyDateRange(Dictionary<string, object> r)
        {
            var type = Att.Str(r["Apply_Type"]);
            if (type == "leave") return (Att.Str(r["Leave_Bgn"]) + " ~ " + Att.Str(r["Leave_End"])).Trim();
            if (type == "resign") return (Att.Str(r["Supply_Date"]) + " " + Att.Str(r["Supply_Time"])).Trim();
            return (Att.Str(r["Appeal_Date"]) + " " + Att.Str(r["Appeal_Time"])).Trim();
        }

        public static string ApplyTitle(Dictionary<string, object> r)
        {
            var type = Att.Str(r["Apply_Type"]);
            if (type == "resign") return (Att.Int(r["Supply_Class"], 1) == 2 ? "下班" : "上班") + "补签";
            if (type == "leave") return "请假（" + (string.IsNullOrEmpty(Att.Str(r["Kind_Name"])) ? Att.Str(r["Kind_No"]) : Att.Str(r["Kind_Name"])) + "）";
            return string.IsNullOrEmpty(Att.Str(r["Appeal_Type"])) ? "考勤申诉" : Att.Str(r["Appeal_Type"]);
        }

        /* ==================== 日志与快照 ==================== */

        public static void WriteLog(SqlSession db, string table, int billId, int action, string fields, string oldValue, string newValue, int source, string userNo, string remark)
        {
            db.Exec(@"INSERT INTO dbo.BS_KqExceptionLog(Bill_Table, Bill_ID, Action, Field_List, Old_Value, New_Value, Source, Operator, Op_Time, Remark)
VALUES (@t, @id, @a, @f, @o, @n, @s, @u, GETDATE(), @r)",
                SqlSession.P("@t", table), SqlSession.P("@id", billId), SqlSession.P("@a", action),
                SqlSession.P("@f", Att.Cut(fields, 200)), SqlSession.P("@o", oldValue == null ? null : Att.Cut(oldValue, 400)),
                SqlSession.P("@n", newValue == null ? null : Att.Cut(newValue, 400)), SqlSession.P("@s", source),
                SqlSession.P("@u", Att.Cut(userNo ?? string.Empty, 20)), SqlSession.P("@r", Att.Cut(remark, 200)));
        }

        public static string Snap(params object[] pairs)
        {
            var parts = new List<string>();
            for (var i = 0; i + 1 < pairs.Length; i += 2)
            {
                var v = pairs[i + 1];
                string text;
                if (v == null) text = "NULL";
                else if (v is bool) text = (bool)v ? "1" : "0";
                else if (v is DateTime) text = ((DateTime)v).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                else text = Convert.ToString(v, CultureInfo.InvariantCulture);
                parts.Add(Att.Str(pairs[i]) + "=" + text);
            }
            return string.Join(";", parts);
        }

        public static string DiffFields(Dictionary<string, object> before, Dictionary<string, object> after)
        {
            var changed = new List<string>();
            foreach (var kv in after)
            {
                object old;
                if (!before.TryGetValue(kv.Key, out old)) { changed.Add(kv.Key); continue; }
                var a = old == null || old == DBNull.Value ? string.Empty : Convert.ToString(old, CultureInfo.InvariantCulture);
                var b = kv.Value == null || kv.Value == DBNull.Value ? string.Empty : Convert.ToString(kv.Value, CultureInfo.InvariantCulture);
                if (!string.Equals(a, b, StringComparison.Ordinal)) changed.Add(kv.Key);
            }
            return string.Join(",", changed);
        }

        public static Dictionary<string, object> LoadBillRow(SqlSession db, string table, int id)
        {
            if (!IsBillTable(table)) return null;
            return db.QuerySingleRow("SELECT * FROM dbo." + table + " WHERE ID_KEY=@id", SqlSession.P("@id", id));
        }

        public static string ColumnText(Dictionary<string, object> r, string col)
        {
            return r.ContainsKey(col) ? Att.Str(r[col]) : string.Empty;
        }

        public static double ColumnDouble(Dictionary<string, object> r, string col)
        {
            if (!r.ContainsKey(col) || r[col] == null || r[col] == DBNull.Value) return 0;
            try { return Convert.ToDouble(r[col], CultureInfo.InvariantCulture); } catch { return 0; }
        }

        public static bool ColumnBool(Dictionary<string, object> r, string col)
        {
            return r.ContainsKey(col) && Att.Bool(r[col]);
        }

        public static string Round2(double value)
        {
            return Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
        }

        /// <summary>把任务参数压成 k=v;k=v 快照（值内不保留分号），供 BS_KqBatchJob.Param_Desc 使用（两后端共用，不依赖 JSON 库）。</summary>
        public static string PackParams(params string[] pairs)
        {
            var list = new List<string>();
            for (var i = 0; i + 1 < pairs.Length; i += 2)
            {
                var val = (pairs[i + 1] ?? string.Empty).Replace(";", ",").Replace("\r", " ").Replace("\n", " ");
                list.Add(pairs[i] + "=" + val);
            }
            return string.Join(";", list);
        }

        public static Dictionary<string, string> UnpackParams(string text)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in (text ?? string.Empty).Split(';'))
            {
                var idx = part.IndexOf('=');
                if (idx <= 0) continue;
                map[part.Substring(0, idx).Trim()] = part.Substring(idx + 1);
            }
            return map;
        }

        /// <summary>CS 批量存储过程把参数拼进动态 SQL，字符串参数中的单引号必须剥离，避免破坏过程内 SQL。</summary>
        public static string ProcLiteral(string value)
        {
            return (value ?? string.Empty).Replace("'", " ").Trim();
        }
    }

    /* ---------- 公共元数据 / 编辑上下文 ---------- */

    public static class AttendanceExceptionMeta
    {
        public static AttResult Meta(string header, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Att.RequireAccount(db, header, false, out ctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                var classes = Exc.LoadClasses(db).Select(r => new
                {
                    classNo = Att.Str(r["ClassNo"]), className = Att.Str(r["ClassName"]), classType = Att.Str(r["ClassType"]),
                    label = "[" + Att.Str(r["ClassType"]) + "] " + Att.Str(r["ClassNo"]) + " " + Att.Str(r["ClassName"]),
                }).ToList();
                var kinds = db.QueryRows("SELECT Kind_No, Kind_Name, ISNULL(BS_Is_Enable,1) AS Enabled FROM dbo.KQ_LeaveKind ORDER BY Kind_No")
                    .Select(r => new { kindNo = Att.Str(r["Kind_No"]), kindName = Att.Str(r["Kind_Name"]), enabled = Att.Bool(r["Enabled"], true) }).ToList();
                var scope = Exc.ListScopeDepts(db, userNo, null);
                var persons = db.QueryRows(@"
SELECT sp.Person_ID, sp.Person_No, sp.Person_Name, sp.Dept_ID, ISNULL(d.Dept_Name,'') AS DeptName, ISNULL(sp.Card_No,'') AS Card_No
  FROM dbo.KQ_Person kp
  JOIN dbo.ST_Person sp ON sp.Person_ID=kp.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID=sp.Dept_ID
 WHERE kp.Person_State=0 ORDER BY sp.Person_No, sp.Person_ID")
                    .Select(r => new { personId = Att.Int(r["Person_ID"]), personNo = Att.Str(r["Person_No"]), personName = Att.Str(r["Person_Name"]),
                        deptId = Att.Int(r["Dept_ID"]), deptName = Att.Str(r["DeptName"]), cardNo = Att.Str(r["Card_No"]),
                        label = Att.Str(r["Person_No"]) + " " + Att.Str(r["Person_Name"]) + (Att.Str(r["DeptName"]).Length > 0 ? "（" + Att.Str(r["DeptName"]) + "）" : string.Empty) })
                    .Where(p => scope == null || scope.Contains(p.deptId)).ToList();
                return AttResult.Success(new
                {
                    account = new { accountCode = ctx.AccountCode, accountName = ctx.AccountName, dateBgn = ctx.DateBgn, dateEnd = ctx.DateEnd, accountFlag = ctx.AccountFlag },
                    auditEnabled = env.Enabled, auditDegraded = env.Degraded, auditWarning = env.Warning,
                    departments = AttendancePersons.DepartmentList(db),
                    classes, leaveTypes = kinds, persons,
                }, env.Warning);
            }
        }

        public static AttResult Context(string header, int personId, string date)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Att.RequireAccount(db, header, false, out ctx);
                if (fail != null) return fail;
                DateTime d;
                if (!Att.IsDate((date ?? string.Empty).Trim(), out d)) return AttResult.Fail(400, Exc.CodeParam, "日期格式应为 yyyy-MM-dd");
                var person = Exc.LoadPerson(db, personId);
                if (person == null) return AttResult.Fail(409, Att.CodePerson, "人员不存在");
                var ds = Att.DateText(d);
                var clsNo = Exc.EffectiveClassNo(db, personId, person.ClassNo, ds, true);
                var className = Exc.ClassName(db, clsNo);
                var sectionCount = Exc.SectionCount(db, clsNo);
                var brush = LoadBrushTokens(db, personId, ds);
                var leaves = db.QueryRows(@"SELECT l.ID_KEY, l.Kind_No, ISNULL(k.Kind_Name,'') AS Kind_Name, l.Leave_Hour, l.IsOutLeave, l.Leave_Sect, l.Leave_TimeBgn, l.Leave_TimeEnd
  FROM dbo.KQ_Leave l LEFT JOIN dbo.KQ_LeaveKind k ON k.Kind_No=l.Kind_No WHERE l.Person_ID=@p AND l.Leave_Date=@d ORDER BY l.ID_KEY", SqlSession.P("@p", personId), SqlSession.P("@d", ds))
                    .Select(r => new { idKey = Att.Int(r["ID_KEY"]), kindNo = Att.Str(r["Kind_No"]), kindName = Att.Str(r["Kind_Name"]), leaveHour = Exc.ColumnDouble(r, "Leave_Hour"),
                        isOutLeave = Exc.ColumnBool(r, "IsOutLeave"), leaveSect = Att.Int(r["Leave_Sect"]), leaveTimeBgn = Att.Str(r["Leave_TimeBgn"]), leaveTimeEnd = Att.Str(r["Leave_TimeEnd"]) }).ToList();
                var rests = db.QueryRows("SELECT ID_KEY, Adjust_Class, Adjust_Hour FROM dbo.KQ_AdjustRest WHERE Person_ID=@p AND Adjust_Date=@d ORDER BY ID_KEY", SqlSession.P("@p", personId), SqlSession.P("@d", ds))
                    .Select(r => new { idKey = Att.Int(r["ID_KEY"]), adjustClass = Att.Int(r["Adjust_Class"]), adjustClassText = Att.Int(r["Adjust_Class"]) == 1 ? "调为上班" : "调为休息", adjustHour = Exc.ColumnDouble(r, "Adjust_Hour") }).ToList();
                var overtimes = db.QueryRows("SELECT ID_KEY, Over_Hour FROM dbo.KQ_Overtime WHERE Person_ID=@p AND Over_Date=@d ORDER BY ID_KEY", SqlSession.P("@p", personId), SqlSession.P("@d", ds))
                    .Select(r => new { idKey = Att.Int(r["ID_KEY"]), overHour = Exc.ColumnDouble(r, "Over_Hour") }).ToList();
                var fills = db.QueryRows("SELECT ID_KEY, Fill_Class, Fill_Hour FROM dbo.KQ_FillAttend WHERE Person_ID=@p AND Fill_Date=@d ORDER BY ID_KEY", SqlSession.P("@p", personId), SqlSession.P("@d", ds))
                    .Select(r => new { idKey = Att.Int(r["ID_KEY"]), fillClass = Att.Int(r["Fill_Class"]), fillClassText = Att.Int(r["Fill_Class"]) == 1 ? "补加班" : "补出勤", fillHour = Exc.ColumnDouble(r, "Fill_Hour") }).ToList();
                var applies = db.QueryRows(@"SELECT TOP 20 Apply_No, Apply_Type, Status, Supply_Date, Supply_Time, Supply_Class, Leave_Bgn, Leave_End, Leave_Hour, Appeal_Date, Appeal_Time, Appeal_Type, Reason
  FROM dbo.WX_KQ_Apply WHERE Person_ID=@p AND Status IN (0,1) AND (Supply_Date=@d OR Appeal_Date=@d OR LEFT(Leave_Bgn,10)=@d OR LEFT(Leave_End,10)=@d OR (Apply_Type='leave' AND LEFT(Leave_Bgn,10)<=@d AND LEFT(Leave_End,10)>=@d)) ORDER BY ID_KEY DESC",
                    SqlSession.P("@p", personId), SqlSession.P("@d", ds))
                    .Select(r => new { applyNo = Att.Str(r["Apply_No"]), applyType = Att.Str(r["Apply_Type"]), applyTypeText = Exc.ApplyTypeText(Att.Str(r["Apply_Type"])),
                        status = Att.Int(r["Status"]), statusText = Exc.StatusText(Att.Int(r["Status"])), dateRange = Exc.ApplyDateRange(r), reason = Att.Str(r["Reason"]) }).ToList();
                var conflictTags = new List<string>();
                if (leaves.Count > 0) conflictTags.Add("当日已有请假");
                if (rests.Any(x => x.adjustClass == 0)) conflictTags.Add("当日调为休息");
                if (rests.Any(x => x.adjustClass == 1)) conflictTags.Add("当日调为上班");
                if (overtimes.Count > 0) conflictTags.Add("当日已登记加班");
                if (fills.Any(x => x.fillClass == 1)) conflictTags.Add("当日已有补加班");
                if (fills.Any(x => x.fillClass == 0)) conflictTags.Add("当日已有补出勤");
                var classStart = Exc.AccountStart(ctx);
                return AttResult.Success(new
                {
                    person = new { personId = person.PersonId, personNo = person.PersonNo, personName = person.PersonName, deptId = person.DeptId, deptName = person.DeptName, cardNo = person.CardNo, active = person.Active, classNo = person.ClassNo },
                    date = ds, classNo = clsNo, className, sectionCount, restDay = Exc.IsRestDay(person, d), brushCards = brush,
                    leaves, rests, overtimes, fills, applies, conflictTags,
                    previousSupplyDate = classStart.HasValue ? Att.DateText(classStart.Value.AddDays(-1)) : null,
                    audit = new { enabled = Exc.LoadAuditEnv(db).Enabled },
                });
            }
        }

        public static List<string> LoadBrushTokens(SqlSession db, int personId, string dateText)
        {
            var tokens = new List<string>();
            try
            {
                var rows = db.QueryRows("SELECT Brush_Data FROM dbo.KQ_BrushCard WHERE Person_ID=@p AND Brush_Date=@d", SqlSession.P("@p", personId), SqlSession.P("@d", dateText));
                foreach (var r in rows)
                {
                    var data = Att.Str(r["Brush_Data"]);
                    foreach (Match m in Regex.Matches(data, @"\b([01]?\d|2[0-3]):[0-5]\d\b"))
                    {
                        var t = m.Value.Length == 4 ? "0" + m.Value : m.Value;
                        if (!tokens.Contains(t)) tokens.Add(t);
                    }
                }
            }
            catch { /* 刷卡表缺失时忽略 */ }
            tokens.Sort(StringComparer.Ordinal);
            return tokens;
        }
    }
}
