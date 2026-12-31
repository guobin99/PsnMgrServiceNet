using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>考勤基础设置统一业务结果：控制器仅负责转成 Api/BsApi 信封。</summary>
    public class AttResult
    {
        public int Status { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
        public object Data { get; set; }
        public string Warning { get; set; }

        /// <summary>同步导出/文件下载时的二进制内容（非空时控制器直接输出文件流）。</summary>
        public byte[] FileBytes { get; set; }
        public string FileName { get; set; }
        public string ContentType { get; set; }

        public bool Ok { get { return Status >= 200 && Status < 400 && Code == "0"; } }

        public static AttResult File(byte[] bytes, string fileName, string contentType)
        {
            return new AttResult { Status = 200, Code = "0", Message = "ok", FileBytes = bytes, FileName = fileName, ContentType = contentType ?? "application/octet-stream" };
        }

        public static AttResult Success(object data, string warning = null, string message = "ok")
        {
            return new AttResult { Status = 200, Code = "0", Message = message, Data = data, Warning = warning };
        }

        public static AttResult Fail(int status, string code, string message, object data = null)
        {
            return new AttResult { Status = status, Code = code, Message = message, Data = data };
        }
    }

    public class AttAccountCtx
    {
        public int IdKey { get; set; }
        public string AccountCode { get; set; }
        public string AccountName { get; set; }
        public DateTime? AccountDate { get; set; }
        public string DateBgn { get; set; }
        public string DateEnd { get; set; }
        public int AccountFlag { get; set; }
        public string Remark { get; set; }
        public string UserNo { get; set; }
        public DateTime? UpdateDate { get; set; }
    }

    public class AttDeptInfo
    {
        public int DeptId { get; set; }
        public int? ParentId { get; set; }
    }

    public static class Att
    {
        public const string CodeNoAccount = "40930";
        public const string CodeAccountDuplicate = "40931";
        public const string CodeAccountState = "40932";
        public const string CodeMonthlyGate = "40933";
        public const string CodeNotLatest = "40934";
        public const string CodeShift = "40935";
        public const string CodeShiftNoLimit = "40936";
        public const string CodeLeaveType = "40937";
        public const string CodeTerminal = "40938";
        public const string CodeParam = "40939";
        public const string CodeSchedule = "40940";
        public const string CodeHoliday = "40941";
        public const string CodePerson = "40942";
        public const string CodeReadonly = "40301";
        public const string CodeOutOfScope = "40302";
        public const string CodeConfirm = "40003";

        private static readonly Regex DateRegex = new Regex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.Compiled);
        private static readonly Regex MonthDayRegex = new Regex(@"^\d{2}-\d{2}$", RegexOptions.Compiled);
        private static readonly Regex TimeRegex = new Regex(@"^(\d{1,2}):(\d{2})$", RegexOptions.Compiled);

        public static string Str(object value)
        {
            if (value == null || value == DBNull.Value) return string.Empty;
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        public static string Trim(object value)
        {
            return Str(value).Trim();
        }

        public static int Int(object value, int fallback = 0)
        {
            if (value == null || value == DBNull.Value) return fallback;
            int result;
            if (value is int) return (int)value;
            if (int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out result)) return result;
            return fallback;
        }

        public static int? NInt(object value)
        {
            if (value == null || value == DBNull.Value) return null;
            var s = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(s)) return null;
            int result;
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out result)) return result;
            return null;
        }

        public static bool Bool(object value, bool fallback = false)
        {
            if (value == null || value == DBNull.Value) return fallback;
            if (value is bool) return (bool)value;
            var s = Str(value).Trim().ToLowerInvariant();
            if (s == "1" || s == "true" || s == "yes" || s == "是") return true;
            if (s == "0" || s == "false" || s == "no" || s == "否") return false;
            return fallback;
        }

        public static bool IsDate(string value, out DateTime date)
        {
            date = DateTime.MinValue;
            var s = (value ?? string.Empty).Trim();
            if (!DateRegex.IsMatch(s)) return false;
            return DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        }

        public static string DateText(DateTime date)
        {
            return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        /// <summary>varchar 字节长度估算：ASCII 1 字节，非 ASCII 2 字节（GBK 口径，用于列宽校验）。</summary>
        public static int DbLen(string value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            var len = 0;
            foreach (var ch in value) len += ch <= 0x7F ? 1 : 2;
            return len;
        }

        public static string Cut(string value, int maxBytes)
        {
            var s = value ?? string.Empty;
            while (s.Length > 0 && DbLen(s) > maxBytes) s = s.Substring(0, s.Length - 1);
            return s;
        }

        public static bool IsAdmin(SqlSession db, string userNo)
        {
            if (string.IsNullOrWhiteSpace(userNo)) return false;
            return db.ScalarInt(
                "SELECT COUNT(1) FROM dbo.ST_UserInfo WHERE User_No=@u AND ISNULL(Is_Del,0)=0 AND (Role_No='Administrators' OR User_No='Admin')",
                SqlSession.P("@u", userNo)) > 0;
        }

        /// <summary>
        /// 部门父子映射：优先按 Dept_No 编号前缀推导（每两位一级，与卡务中心 CardDepartmentsController /
        /// OrgPermissionHelper.GetParentNo 一致）；仅当编号推导不出父级时才回退 BS_Parent_ID。
        /// 当前库 BS_Parent_ID 普遍为 NULL，若只依赖该列会导致选上级部门时带不出下级人员。
        /// </summary>
        public static Dictionary<int, List<int>> DeptChildrenMap(SqlSession db)
        {
            var rows = db.QueryRows("SELECT Dept_ID, Dept_No, BS_Parent_ID FROM dbo.ST_Department");
            var byNo = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows)
            {
                var no = Trim(r["Dept_No"]);
                var id = Int(r["Dept_ID"]);
                if (no.Length > 0 && id > 0 && !byNo.ContainsKey(no)) byNo[no] = id;
            }
            var children = new Dictionary<int, List<int>>();
            foreach (var r in rows)
            {
                var id = Int(r["Dept_ID"]);
                if (id <= 0) continue;
                var no = Trim(r["Dept_No"]);
                var parentId = 0;
                if (no.Length > 2)
                {
                    var parentNo = no.Substring(0, no.Length - 2);
                    int mapped;
                    if (byNo.TryGetValue(parentNo, out mapped) && mapped != id) parentId = mapped;
                }
                if (parentId <= 0)
                {
                    var cached = NInt(r["BS_Parent_ID"]) ?? 0;
                    if (cached > 0 && cached != id) parentId = cached;
                }
                if (parentId <= 0) continue;
                List<int> list;
                if (!children.TryGetValue(parentId, out list))
                {
                    list = new List<int>();
                    children[parentId] = list;
                }
                list.Add(id);
            }
            return children;
        }

        /// <summary>展开给定部门及其所有下级部门（含数据范围），口径与部门树一致。</summary>
        public static HashSet<int> DeptSubtreeSet(SqlSession db, IEnumerable<int> rootIds)
        {
            var children = DeptChildrenMap(db);
            var set = new HashSet<int>();
            var queue = new Queue<int>();
            if (rootIds != null)
                foreach (var id in rootIds) if (id > 0 && set.Add(id)) queue.Enqueue(id);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                List<int> list;
                if (!children.TryGetValue(current, out list)) continue;
                foreach (var child in list) if (set.Add(child)) queue.Enqueue(child);
            }
            return set;
        }

        /// <summary>数据范围：管理员不受限；其他用户取 ST_DeptRight(Check_State=0) 并按部门树向下展开。</summary>
        public static HashSet<int> AllowedDeptIds(SqlSession db, string userNo, out bool unrestricted)
        {
            unrestricted = IsAdmin(db, userNo);
            var set = new HashSet<int>();
            if (unrestricted) return set;
            if (string.IsNullOrWhiteSpace(userNo)) return set;

            var explicitIds = db.QueryRows(
                "SELECT DISTINCT Dept_ID FROM dbo.ST_DeptRight WHERE User_No=@u AND Check_State=0",
                SqlSession.P("@u", userNo))
                .Select(r => Int(r["Dept_ID"])).Where(id => id > 0).ToList();
            if (explicitIds.Count == 0) return set;

            return DeptSubtreeSet(db, explicitIds);
        }

        public static bool InScope(int deptId, HashSet<int> allowed, bool unrestricted)
        {
            return unrestricted || allowed.Contains(deptId);
        }

        public static AttResult RequireAccount(SqlSession db, string headerCode, bool write, out AttAccountCtx ctx)
        {
            ctx = null;
            var code = (headerCode ?? string.Empty).Trim();
            if (code.Length == 0)
                return AttResult.Fail(409, CodeNoAccount, "请先选择账套后再进入考勤管理");
            ctx = db.QuerySingle<AttAccountCtx>(@"
SELECT ID_KEY AS IdKey, Account_Code AS AccountCode, Account_Name AS AccountName, Account_Date AS AccountDate,
       Date_Bgn AS DateBgn, Date_End AS DateEnd, Account_Flag AS AccountFlag, Remark AS Remark,
       User_No AS UserNo, Update_Date AS UpdateDate
  FROM dbo.KQ_Account WHERE Account_Code=@code", SqlSession.P("@code", code));
            if (ctx == null)
            {
                ctx = null;
                return AttResult.Fail(409, CodeNoAccount, "账套[" + code + "]不存在，请重新选择账套");
            }
            if (write && ctx.AccountFlag != 0)
            {
                var state = ctx.AccountFlag == 1 ? "已结转" : "已转入";
                var name = ctx.AccountCode;
                ctx = null;
                return AttResult.Fail(409, CodeAccountState, "账套[" + name + "]" + state + "，仅允许只读查看");
            }
            return null;
        }

        public static string FlagText(int flag)
        {
            if (flag == 0) return "未结转";
            if (flag == 1) return "已结转";
            if (flag == 2) return "已转入";
            return "未知";
        }

        /// <summary>会话级应用锁：事务提交不会释放，调用方必须在结束时 ReleaseAppLock。</summary>
        public static bool TryAppLock(SqlSession db, string resource, int timeoutMs)
        {
            try
            {
                var value = db.Scalar(
                    "DECLARE @r int; EXEC @r = sp_getapplock @Resource=@res, @LockMode='Exclusive', @LockOwner='Session', @LockTimeout=@to; SELECT @r;",
                    SqlSession.P("@res", resource), SqlSession.P("@to", timeoutMs));
                return value != null && Int(value, -999) >= 0;
            }
            catch
            {
                return false;
            }
        }

        public static void ReleaseAppLock(SqlSession db, string resource)
        {
            try
            {
                db.Scalar("EXEC sp_releaseapplock @Resource=@res, @LockOwner='Session';", SqlSession.P("@res", resource));
            }
            catch
            {
                // 连接释放时锁自动释放
            }
        }

        public static string Config(SqlSession db, string key, string fallback)
        {
            try
            {
                var value = db.Scalar("SELECT Config_Value FROM dbo.BS_SysConfig WHERE Config_Key=@k", SqlSession.P("@k", key));
                return value == null ? fallback : Str(value);
            }
            catch
            {
                return fallback;
            }
        }

        public static int ConfigInt(SqlSession db, string key, int fallback)
        {
            int result;
            return int.TryParse(Config(db, key, string.Empty), out result) ? result : fallback;
        }

        public static void Audit(SqlSession db, string userNo, string module, string action, string target, string targetKey, string before, string after, string message)
        {
            try
            {
                db.Exec(@"INSERT INTO dbo.BS_OperLog(User_No, Module, Action, Target, Target_Key, Before_Value, After_Value, Result, Message, Opt_Time)
VALUES (@u, @m, @a, @t, @k, @b, @af, 0, @msg, GETDATE())",
                    SqlSession.P("@u", Cut(userNo, 20)),
                    SqlSession.P("@m", Cut("attendance-" + module, 30)),
                    SqlSession.P("@a", Cut(action, 30)),
                    SqlSession.P("@t", Cut(target, 100)),
                    SqlSession.P("@k", Cut(targetKey, 50)),
                    SqlSession.P("@b", before),
                    SqlSession.P("@af", after),
                    SqlSession.P("@msg", Cut(message, 500)));
            }
            catch
            {
                // 审计失败不阻断主业务
            }
        }

        public static void PersonLog(SqlSession db, int personId, int changeType, string fields, string oldValue, string newValue, string userNo, string remark)
        {
            db.Exec(@"INSERT INTO dbo.BS_KqPersonLog(Person_ID, Change_Type, Field_List, Old_Value, New_Value, Operator, Op_Time, Remark)
VALUES (@p, @ct, @f, @o, @n, @u, GETDATE(), @r)",
                SqlSession.P("@p", personId),
                SqlSession.P("@ct", changeType),
                SqlSession.P("@f", Cut(fields, 200)),
                SqlSession.P("@o", Cut(oldValue, 400)),
                SqlSession.P("@n", Cut(newValue, 400)),
                SqlSession.P("@u", Cut(userNo, 20)),
                SqlSession.P("@r", Cut(remark, 200)));
        }

        /// <summary>MM-DD 合法日期校验：按闰年 2000 拼接，允许 02-29。</summary>
        public static bool IsMonthDay(string value, out int month, out int day)
        {
            month = 0; day = 0;
            var s = (value ?? string.Empty).Trim();
            if (!MonthDayRegex.IsMatch(s)) return false;
            month = Int(s.Substring(0, 2));
            day = Int(s.Substring(3, 2));
            if (month < 1 || month > 12 || day < 1 || day > 31) return false;
            return day <= DateTime.DaysInMonth(2000, month);
        }

        /// <summary>解析 HH:MM（允许 24:00–47:59 表示次日），返回从当日 00:00 起的分钟数。</summary>
        public static bool TryParseKqTime(string value, out int minutes, out string normalized)
        {
            minutes = 0; normalized = null;
            var s = (value ?? string.Empty).Trim();
            if (s.Length == 0) return false;
            var m = TimeRegex.Match(s);
            if (!m.Success) return false;
            var hour = Int(m.Groups[1].Value, -1);
            var minute = Int(m.Groups[2].Value, -1);
            if (hour < 0 || hour > 47 || minute < 0 || minute > 59) return false;
            minutes = hour * 60 + minute;
            normalized = hour.ToString("00", CultureInfo.InvariantCulture) + ":" + minute.ToString("00", CultureInfo.InvariantCulture);
            return true;
        }

        public static string SafeJsonText(string value)
        {
            if (value == null) return string.Empty;
            return value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
        }
    }
}
