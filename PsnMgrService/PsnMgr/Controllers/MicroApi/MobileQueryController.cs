using log4net;
using Newtonsoft.Json;
using PsnMgr.FaceDetect;
using PsnMgr.Models;
using PsnMgr.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Entity;
using System.Diagnostics;
using System.Globalization;
using System.Data.SqlClient;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Net.Http;
using System.Net;
using System.Security.Claims;
using System.Web.Http;
using System.Configuration;
using System.Web.Hosting;
using System.Xml.Linq;

namespace PsnMgr.Controllers.Api
{
    /// <summary>
    /// 移动端查询服务：通行记录(附加8)、考勤(附加10/11)、请假(附加9)、
    /// 付款码/通行码(附加3)、人脸采集(附加12)、食堂订餐(附加13)
    /// </summary>
    [Authorize, RoutePrefix("api/m")]
    public class MobileQueryController : ApiController
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(MobileQueryController));
        private PsnMgrEntities db = new PsnMgrEntities();
        private int Pid => int.Parse((User as ClaimsPrincipal).Claims.First(c => c.Type == "PersonId").Value);

        // ================= 附加8：门禁通行记录 / 门禁权限 =================
        /// <summary>事件字典：Event_Code → 事件信息（Event_Code 在不同 Event_Type 下可能重复，取第一条）</summary>
        private Dictionary<int, MJ_EventInfo> EventDict()
        {
            return db.MJ_EventInfo.AsNoTracking().ToList()
                .GroupBy(x => (int)x.Event_Code)
                .ToDictionary(g => g.Key, g => g.First());
        }

        /// <summary>门字典：(Ctrl_No|Door_No) → 门名称，用于补全记录里缺失的 Door_Name</summary>
        private Dictionary<string, MJ_Door> DoorDict()
        {
            return db.MJ_Door.AsNoTracking().ToList()
                .GroupBy(x => DoorKey(x.Ctrl_No, x.Door_No))
                .ToDictionary(g => g.Key, g => g.First());
        }

        private static string DoorKey(string ctrlNo, int? doorNo)
        {
            return (ctrlNo ?? "").Trim() + "|" + (doorNo.HasValue ? doorNo.Value.ToString() : "");
        }

        /// <summary>门名称：优先用记录里的 Door_Name（历史快照），为空再按 Ctrl_No+Door_No 回查 MJ_Door</summary>
        private static string ResolveDoorName(string doorName, string ctrlNo, int? doorNo, Dictionary<string, MJ_Door> doors)
        {
            if (!string.IsNullOrEmpty(doorName)) return doorName;
            MJ_Door d;
            if (doors != null && doors.TryGetValue(DoorKey(ctrlNo, doorNo), out d) && d != null && !string.IsNullOrEmpty(d.Door_Name))
                return d.Door_Name;
            return (ctrlNo ?? "") + (doorNo.HasValue ? "-" + doorNo.Value : "");
        }

        /// <summary>事件名称（通行方式 / 异常原因），查不到返回空串</summary>
        private static string EventName(int? eventCode, Dictionary<int, MJ_EventInfo> events)
        {
            if (!eventCode.HasValue || events == null) return "";
            MJ_EventInfo e;
            return events.TryGetValue(eventCode.Value, out e) && e != null ? (e.Event_Name ?? "") : "";
        }

        /// <summary>正常通行记录（MJ_NormalRecord，通行方式取自 MJ_EventInfo）</summary>
        [HttpGet, Route("access/normal")]
        public IHttpActionResult AccessNormal(string bgn, string end, int page = 1, int size = 20)
        {
            if (page < 1) page = 1;
            if (size < 1 || size > 200) size = 20;
            // 起止都按「当天」闭区间处理：bgn 00:00 ~ end 次日 00:00（不含），避免原来的多算一天
            DateTime dtBgn = ParseDate(bgn, DateTime.Now.AddDays(-30)).Date;
            DateTime dtEnd = ParseDate(end, DateTime.Now).Date.AddDays(1);

            var events = EventDict();
            var doors = DoorDict();
            var rows = db.MJ_NormalRecord.AsNoTracking()
                .Where(r => r.Person_ID == Pid && r.BrushCard_Time >= dtBgn && r.BrushCard_Time < dtEnd)
                .OrderByDescending(r => r.BrushCard_Time)
                .Skip((page - 1) * size).Take(size).ToList();

            return Ok(rows.Select(r => new
            {
                id = r.ID_KEY,
                time = r.BrushCard_Time,
                ctrlNo = r.Ctrl_No,
                doorNo = r.Door_No,
                door = ResolveDoorName(r.Door_Name, r.Ctrl_No, r.Door_No, doors),
                cardNo = r.Card_No,
                eventCode = r.Event_Code,
                passType = EventName(r.Event_Code, events),
                inDoor = r.Is_InDoor,
                direction = r.Is_InDoor ? "进" : "出",
                result = "success"
            }).ToList());
        }

        /// <summary>
        /// 异常通行记录（MJ_AbnormRecord）。该表没有 Person_ID，只能按卡号匹配：
        /// 卡号取 ST_Person.Card_No；异常原因取 MJ_EventInfo.Event_Name（如「无此卡」「权限不足」）。
        /// </summary>
        [HttpGet, Route("access/abnorm")]
        public IHttpActionResult AccessAbnorm(string bgn, string end, int page = 1, int size = 20)
        {
            if (page < 1) page = 1;
            if (size < 1 || size > 200) size = 20;
            DateTime dtBgn = ParseDate(bgn, DateTime.Now.AddDays(-30)).Date;
            DateTime dtEnd = ParseDate(end, DateTime.Now).Date.AddDays(1);

            string cardNo = db.ST_Person.Where(p => p.Person_ID == Pid).Select(p => p.Card_No).FirstOrDefault();
            if (string.IsNullOrEmpty(cardNo)) return Ok(new List<object>());

            var events = EventDict();
            var doors = DoorDict();
            var rows = db.MJ_AbnormRecord.AsNoTracking()
                .Where(r => r.Card_No == cardNo && r.BrushCard_Time >= dtBgn && r.BrushCard_Time < dtEnd)
                .OrderByDescending(r => r.BrushCard_Time)
                .Skip((page - 1) * size).Take(size).ToList();

            return Ok(rows.Select(r =>
            {
                string name = EventName(r.Event_Code, events);
                return new
                {
                    id = r.ID_KEY,
                    time = r.BrushCard_Time,
                    ctrlNo = r.Ctrl_No,
                    doorNo = r.Door_No,
                    door = ResolveDoorName(r.Door_Name, r.Ctrl_No, r.Door_No, doors),
                    cardNo = r.Card_No,
                    eventCode = r.Event_Code,
                    reason = string.IsNullOrEmpty(name) ? "未记录的异常" : name,
                    inDoor = r.Is_InDoor,
                    direction = r.Is_InDoor ? "进" : "出",
                    result = "failed"
                };
            }).ToList());
        }

        /// <summary>门列表（MJ_Door + MJ_Controller），供通行记录页做门筛选，避免前端硬编码门名</summary>
        [HttpGet, Route("access/doors")]
        public IHttpActionResult AccessDoors()
        {
            var ctrls = db.MJ_Controller.AsNoTracking().ToList()
                .GroupBy(x => x.Ctrl_No).ToDictionary(g => g.Key, g => g.First().Ctrl_Name);
            var rows = db.MJ_Door.AsNoTracking().ToList()
                .OrderBy(x => x.Ctrl_No).ThenBy(x => x.Door_No)
                .Select(x =>
                {
                    string ctrlName;
                    ctrls.TryGetValue(x.Ctrl_No, out ctrlName);
                    return new
                    {
                        ctrlNo = x.Ctrl_No,
                        doorNo = x.Door_No,
                        doorName = x.Door_Name,
                        ctrlName = ctrlName ?? ""
                    };
                }).ToList();
            return Ok(rows);
        }

        /// <summary>最近一次通行（正常记录最新一条），通行码页「最近一次通行」用</summary>
        [HttpGet, Route("access/latest")]
        public IHttpActionResult AccessLatest()
        {
            var events = EventDict();
            var doors = DoorDict();
            var r = db.MJ_NormalRecord.AsNoTracking()
                .Where(x => x.Person_ID == Pid)
                .OrderByDescending(x => x.BrushCard_Time)
                .FirstOrDefault();
            if (r == null) return Ok(new { hasData = false });

            return Ok(new
            {
                hasData = true,
                id = r.ID_KEY,
                time = r.BrushCard_Time,
                door = ResolveDoorName(r.Door_Name, r.Ctrl_No, r.Door_No, doors),
                passType = EventName(r.Event_Code, events),
                inDoor = r.Is_InDoor,
                direction = r.Is_InDoor ? "进" : "出"
            });
        }

        /// <summary>
        /// 当前人员的门禁权限：MJ_PsnDoorRight（人员门禁权限）
        ///   JOIN MJ_Door（Ctrl_No + Door_No → Door_Name）、MJ_Controller（→ Ctrl_Name）
        ///   LEFT JOIN MJ_PsnInOutTime（PsnTime_No → 时段名称）
        ///   LEFT JOIN MJ_PsnInOutTimeSub（时段明细：TimeSect_ID >= 1 的 Start_Time~End_Time 为有效时间窗）
        /// 说明：TimeSect_ID = -1 的行表示该小组对应的连续天数（周期定义），不参与「当前是否在时段内」判断；
        ///       未配置时段或无有效时间窗 → 视为全天可通行；
        ///       是否在时段内只按「当天时刻」判断，节假日/跨天周期等规则最终以门禁设备校验为准。
        /// </summary>
        [HttpGet, Route("access/rights")]
        public IHttpActionResult AccessRights()
        {
            var rights = db.MJ_PsnDoorRight.AsNoTracking().Where(x => x.Person_ID == Pid).ToList();
            if (rights.Count == 0) return Ok(new List<object>());

            var doors = DoorDict();
            var ctrls = db.MJ_Controller.AsNoTracking().ToList()
                .GroupBy(x => x.Ctrl_No).ToDictionary(g => g.Key, g => g.First().Ctrl_Name);
            var timeNames = db.MJ_PsnInOutTime.AsNoTracking().ToList()
                .GroupBy(x => x.PsnTime_No).ToDictionary(g => g.Key, g => g.First().PsnTime_Name);
            var allSubs = db.MJ_PsnInOutTimeSub.AsNoTracking().ToList();

            TimeSpan now = DateTime.Now.TimeOfDay;
            var list = new List<object>();
            foreach (var r in rights.OrderBy(x => x.Ctrl_No).ThenBy(x => x.Door_No))
            {
                MJ_Door door;
                doors.TryGetValue(DoorKey(r.Ctrl_No, r.Door_No), out door);

                string ctrlName;
                ctrls.TryGetValue(r.Ctrl_No, out ctrlName);

                string timeName = "";
                if (r.PsnTime_No.HasValue) timeNames.TryGetValue(r.PsnTime_No.Value, out timeName);

                // 只取有效时间窗（TimeSect_ID >= 1），-1 是周期天数定义
                var wins = r.PsnTime_No.HasValue
                    ? allSubs.Where(s => s.PsnTime_No == r.PsnTime_No.Value && s.TimeSect_ID >= 1)
                             .OrderBy(s => s.Start_Time).ToList()
                    : new List<MJ_PsnInOutTimeSub>();
                bool allDay = wins.Count == 0;
                bool inTime = allDay || wins.Any(w => InTimeWindow(now, w.Start_Time, w.End_Time));

                list.Add(new
                {
                    ctrlNo = r.Ctrl_No,
                    doorNo = r.Door_No,
                    doorName = door != null ? door.Door_Name : ResolveDoorName(null, r.Ctrl_No, r.Door_No, doors),
                    ctrlName = ctrlName ?? "",
                    psnTimeNo = r.PsnTime_No ?? 0,
                    psnTimeName = timeName ?? "",
                    allDay = allDay,
                    timeRanges = wins.Select(w => (w.Start_Time ?? "") + "-" + (w.End_Time ?? "")).ToList(),
                    inTimeNow = inTime,
                    firstCardOpen = r.FirstCardOpen
                });
            }
            return Ok(list);
        }

        /// <summary>当前时刻是否落在时段窗口内；起止相同视为全天，Start &gt; End 视为跨夜时段</summary>
        private static bool InTimeWindow(TimeSpan now, string start, string end)
        {
            TimeSpan s, e;
            if (!TryHhMm(start, out s) || !TryHhMm(end, out e)) return false;
            if (s == e) return true;
            return s < e ? (now >= s && now <= e) : (now >= s || now <= e);
        }

        /// <summary>解析 'HH:mm'（兼容 'HH:mm:ss'），失败返回 false</summary>
        private static bool TryHhMm(string s, out TimeSpan v)
        {
            v = TimeSpan.Zero;
            if (string.IsNullOrEmpty(s)) return false;
            s = s.Trim();
            if (s.Length > 5) s = s.Substring(0, 5);
            TimeSpan tmp;
            if (TimeSpan.TryParse(s, out tmp)) { v = tmp; return true; }
            return false;
        }

        // ================= 附加10/11：考勤 =================
        /// <summary>补算节流：同一人 5 分钟内只触发一次 KQ_pd_CalcDaily，避免并发/重复进入页面时反复重算</summary>
        private static readonly ConcurrentDictionary<int, CalcGuard> CalcGuards = new ConcurrentDictionary<int, CalcGuard>();
        private const int CalcThrottleMinutes = 5;
        private const int AttendanceMaxRangeDays = 62;
        private const int CalcCommandTimeout = 120;
        /// <summary>缺失日补算后仍无记录（休息日、未排班、未入职）时，该日期多久内不再重复触发计算</summary>
        private const int AttemptedRetryMinutes = 30;

        private sealed class CalcGuard
        {
            public readonly object Sync = new object();
            public DateTime LastCalc = DateTime.MinValue;
            /// <summary>缺失日补算登记：考勤日期 -> 最近一次已尝试计算的时间</summary>
            public readonly Dictionary<string, DateTime> AttemptedDays = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        }

        /// <summary>
        /// H5「我的考勤」取每日考勤。
        /// KQ_Account 中 Account_Flag=0 的记录给出分界 Date_Bgn：晚于该日期的取 KQ_Daily，其余取 KQ_DailyHistory；
        /// 跨分界的区间按两段分别查询后合并（旧实现只按 end 判定整段取一张表，跨账套时前半段会整体缺失）。
        /// 需要从 KQ_Daily 取数时，逐日检查该人是否有记录：任一天缺失就先执行 KQ_pd_CalcDaily 补算，
        /// 只算当前登录人、只算到今天；最近 3 天按节流重算。
        /// </summary>
        [HttpGet, Route("attendance/daily")]
        public IHttpActionResult Attendance(string bgn, string end)
        {
            var sw = Stopwatch.StartNew();
            DateTime bgnDate, endDate;
            if (!TryParseYmd(bgn, out bgnDate) || !TryParseYmd(end, out endDate) || bgnDate > endDate)
                return Fail("INVALID_RANGE", "日期范围错误，格式 yyyy-MM-dd");
            if ((endDate - bgnDate).TotalDays + 1 > AttendanceMaxRangeDays)
                return Fail("RANGE_TOO_LARGE", "查询区间不能超过 " + AttendanceMaxRangeDays + " 天");

            List<AttendanceRow> rows;
            bool calculated;
            string source;
            Dictionary<string, ClassInfo> classes;
            try
            {
                // 查询与补算分离：EnsureCalculated 只负责把缺的算出来，GetAttendance 只读
                calculated = EnsureCalculated(bgnDate, endDate);
                rows = GetAttendance(bgnDate, endDate, out source, out classes);
            }
            catch (Exception ex)
            {
                log.Error("考勤查询失败 PersonId=" + Pid + " " + Ymd(bgnDate) + "~" + Ymd(endDate), ex);
                return Fail("ATTENDANCE_QUERY_FAILED", "考勤数据读取失败，请稍后重试");
            }

            sw.Stop();
            // 埋点：谁、什么区间、取到几张表、是否触发了重算、多久、多少行
            log.Info("attendance/daily PersonId=" + Pid + " range=" + Ymd(bgnDate) + "~" + Ymd(endDate)
                + " source=" + source + " calculated=" + calculated
                + " rows=" + rows.Count + " elapsed=" + sw.ElapsedMilliseconds + "ms");

            return Ok(new
            {
                success = true,
                source = source,                              // daily | history | mixed | none
                calculated = calculated,                       // 本次是否执行了 KQ_pd_CalcDaily
                asOf = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                rows = rows,
                // 班次定义：Class_No -> { className, segments[] }，segments 只含当天班次需要打卡的时段
                classes = classes,
                summary = BuildSummary(rows)
            });
        }

        /// <summary>
        /// 按账套分界取数：考勤日期 &lt;= Date_Bgn 取 KQ_DailyHistory，晚于它的取 KQ_Daily，两段合并后按日期排序。
        /// source 供前端区分数据来源（跨账套区间为 mixed）。
        /// </summary>
        private List<AttendanceRow> GetAttendance(DateTime bgnDate, DateTime endDate,
            out string source, out Dictionary<string, ClassInfo> classes)
        {
            var classInfos = ClassInfoDict();
            var rows = new List<AttendanceRow>();
            bool hasHistory = false, hasDaily = false;
            DateTime? split = AccountSplitDate();

            // 历史段：考勤日期 <= Date_Bgn（没有账套记录时不存在历史段）
            if (split.HasValue && bgnDate <= split.Value)
            {
                DateTime histEnd = endDate < split.Value ? endDate : split.Value;
                foreach (var d in QueryDailyHistory(bgnDate, histEnd))
                    rows.Add(ToRow(d, classInfos));
                hasHistory = true;
            }

            // 活动段：考勤日期 > Date_Bgn
            DateTime dailyBgn = (split.HasValue && bgnDate <= split.Value) ? split.Value.AddDays(1) : bgnDate;
            if (dailyBgn <= endDate)
            {
                foreach (var d in QueryDaily(dailyBgn, endDate))
                    rows.Add(ToRow(d, classInfos));
                hasDaily = true;
            }

            source = hasHistory && hasDaily ? "mixed" : hasHistory ? "history" : hasDaily ? "daily" : "none";
            // 只下发本次结果用到的班次定义，前端据此渲染「当天班次需要打卡的时段」
            classes = CollectClasses(rows, classInfos);
            return rows.OrderBy(r => r.Date ?? string.Empty, StringComparer.Ordinal).ToList();
        }

        private static Dictionary<string, ClassInfo> CollectClasses(
            List<AttendanceRow> rows, Dictionary<string, ClassInfo> all)
        {
            var used = new Dictionary<string, ClassInfo>(StringComparer.OrdinalIgnoreCase);
            if (rows == null || all == null) return used;
            foreach (var r in rows)
            {
                if (string.IsNullOrEmpty(r.ClassNo) || used.ContainsKey(r.ClassNo)) continue;
                ClassInfo info;
                if (all.TryGetValue(r.ClassNo, out info)) used[r.ClassNo] = info;
            }
            return used;
        }

        /// <summary>区间汇总，供 H5 / 小程序直接渲染，避免前端各算一套</summary>
        private static AttendanceSummary BuildSummary(List<AttendanceRow> rows)
        {
            var s = new AttendanceSummary();
            if (rows == null || rows.Count == 0) return s;
            foreach (var r in rows)
            {
                double must = r.Must ?? 0, fact = r.Fact ?? 0;
                if (must > 0) { s.MustDays++; s.MustHours += must; }
                if (fact > 0) { s.FactDays++; s.FactHours += fact; }
                if ((r.Absent ?? 0) > 0) s.AbsentCount++;
                if ((r.Late ?? 0) > 0) s.LateCount++;
                if ((r.Early ?? 0) > 0) s.EarlyCount++;
                if ((r.LeaveHour ?? 0) > 0) { s.LeaveCount++; s.LeaveHours += r.LeaveHour ?? 0; }
                if ((r.OtHour ?? 0) > 0) s.OtHours += r.OtHour ?? 0;
            }
            s.MustHours = Math.Round(s.MustHours, 2);
            s.FactHours = Math.Round(s.FactHours, 2);
            s.LeaveHours = Math.Round(s.LeaveHours, 2);
            s.OtHours = Math.Round(s.OtHours, 2);
            // 出勤率：实出勤天数 / 应出勤天数
            s.Rate = s.MustDays > 0 ? Math.Round(s.FactDays * 100.0 / s.MustDays, 1) : 0;
            return s;
        }

        /// <summary>接口统一失败体：HTTP 400 + { success:false, code, message }，前端不必再猜纯文本</summary>
        private IHttpActionResult Fail(string code, string message)
        {
            return Content(HttpStatusCode.BadRequest, new
            {
                success = false,
                code = code,
                message = message
            });
        }

        /// <summary>账套分界日：Account_Flag=0 那条记录的 Date_Bgn；无记录或解析失败返回 null（整段按活动表处理）</summary>
        private DateTime? AccountSplitDate()
        {
            var acct = db.KQ_Account.AsNoTracking().FirstOrDefault(a => a.Account_Flag == 0);
            if (acct == null) return null;
            DateTime d;
            return DateTime.TryParse(acct.Date_Bgn, out d) ? (DateTime?)d.Date : null;
        }

        /// <summary>活动表查询。Worktime_Date 是 varchar('yyyy-MM-dd')，直接比较才能命中索引（string.Compare 会被翻译成 CASE，无法走索引）</summary>
        private List<KQ_Daily> QueryDaily(DateTime bgn, DateTime end)
        {
            const string sql = "SELECT * FROM dbo.KQ_Daily "
                + "WHERE Person_ID = @p0 AND Worktime_Date >= @p1 AND Worktime_Date <= @p2 ORDER BY Worktime_Date";
            return db.KQ_Daily.SqlQuery(sql, Pid, Ymd(bgn), Ymd(end)).AsNoTracking().ToList();
        }

        /// <summary>历史表查询（表结构同 KQ_Daily）</summary>
        private List<KQ_DailyHistory> QueryDailyHistory(DateTime bgn, DateTime end)
        {
            const string sql = "SELECT * FROM dbo.KQ_DailyHistory "
                + "WHERE Person_ID = @p0 AND Worktime_Date >= @p1 AND Worktime_Date <= @p2 ORDER BY Worktime_Date";
            return db.KQ_DailyHistory.SqlQuery(sql, Pid, Ymd(bgn), Ymd(end)).AsNoTracking().ToList();
        }

        /// <summary>区间内该人 KQ_Daily 已有记录的日期集合（用于逐日判断缺失）</summary>
        private HashSet<string> ExistingDates(DateTime bgn, DateTime end)
        {
            const string sql = "SELECT DISTINCT Worktime_Date FROM dbo.KQ_Daily "
                + "WHERE Person_ID = @p0 AND Worktime_Date >= @p1 AND Worktime_Date <= @p2";
            return new HashSet<string>(
                db.Database.SqlQuery<string>(sql, Pid, Ymd(bgn), Ymd(end)).ToList(),
                StringComparer.Ordinal);
        }

        /// <summary>
        /// 必要时补算每日考勤。只处理活动段、只算到今天为止（不写未来日期的考勤行）。
        /// 逐日检查：区间内任一天在 KQ_Daily 没有该人的记录就补算该段（旧实现只在整段行数为 0 时补算，
        /// 中间某天缺记录会一直空缺）；最近 3 天有记录也按 CalcThrottleMinutes 节流重算。
        /// 补算后仍无记录的日期（休息日、未排班等）按 AttemptedRetryMinutes 冷却，避免每次请求都触发。
        /// </summary>
        /// <returns>本次是否真正执行了 KQ_pd_CalcDaily</returns>
        private bool EnsureCalculated(DateTime bgn, DateTime end)
        {
            DateTime today = DateTime.Today;
            if (bgn > today) return false;                        // 整段都是未来日期，无需计算
            DateTime calcEnd = end > today ? today : end;   // 未来日期不计算

            var guard = CalcGuards.GetOrAdd(Pid, k => new CalcGuard());
            lock (guard.Sync)
            {
                PruneAttempted(guard);

                var existing = ExistingDates(bgn, calcEnd);
                var missing = new HashSet<string>(StringComparer.Ordinal);
                var targets = new SortedSet<DateTime>();
                DateTime recentFrom = today.AddDays(-3);
                bool throttled = guard.LastCalc != DateTime.MinValue
                    && DateTime.Now - guard.LastCalc < TimeSpan.FromMinutes(CalcThrottleMinutes);

                for (DateTime d = bgn; d <= calcEnd; d = d.AddDays(1))
                {
                    string key = Ymd(d);
                    if (!existing.Contains(key))
                    {
                        // 缺任何一天都要补算；仅当冷却期内已尝试过且仍无记录时跳过
                        missing.Add(key);
                        if (!AttemptedRecently(guard, key)) targets.Add(d);
                    }
                    else if (d >= recentFrom && !throttled)
                    {
                        // 有记录但落在最近 3 天：打卡/审批数据可能仍在变化，按节流重算
                        targets.Add(d);
                    }
                }

                if (targets.Count == 0) return false;

                int? oldTimeout = db.Database.CommandTimeout;
                var calcSw = Stopwatch.StartNew();
                try
                {
                    db.Database.CommandTimeout = CalcCommandTimeout;
                    foreach (var seg in ToSegments(targets))
                    {
                        // 必须传 @PersonList：不传时过程会取 KQ_Person 全量人员，等于一个人查考勤、全公司重算
                        db.Database.ExecuteSqlCommand("EXEC dbo.KQ_pd_CalcDaily @DateBgn, @DateEnd, @PersonList",
                            new SqlParameter("@DateBgn", Ymd(seg.Key)),
                            new SqlParameter("@DateEnd", Ymd(seg.Value)),
                            new SqlParameter("@PersonList", Pid.ToString()));

                        // 只登记真正缺失的日期：补算后仍无行说明当天本就没有考勤行，冷却期内不再重复触发
                        for (DateTime d = seg.Key; d <= seg.Value; d = d.AddDays(1))
                        {
                            string key = Ymd(d);
                            if (missing.Contains(key)) guard.AttemptedDays[key] = DateTime.Now;
                        }
                    }
                    guard.LastCalc = DateTime.Now;
                    calcSw.Stop();
                    log.Info("KQ_pd_CalcDaily PersonId=" + Pid + " bgn=" + Ymd(bgn) + " end=" + Ymd(calcEnd)
                        + " targetDays=" + targets.Count + " elapsed=" + calcSw.ElapsedMilliseconds + "ms");
                    return true;
                }
                catch (Exception ex)
                {
                    // 计算失败不影响已有记录读取；下次请求会重试（LastCalc 不更新）
                    log.Error("KQ_pd_CalcDaily 执行失败 PersonId=" + Pid + " " + Ymd(bgn) + "~" + Ymd(calcEnd)
                        + " elapsed=" + calcSw.ElapsedMilliseconds + "ms", ex);
                    return false;
                }
                finally
                {
                    db.Database.CommandTimeout = oldTimeout;
                }
            }
        }

        /// <summary>缺失日是否在冷却期内刚尝试过补算</summary>
        private static bool AttemptedRecently(CalcGuard guard, string key)
        {
            DateTime at;
            if (!guard.AttemptedDays.TryGetValue(key, out at)) return false;
            if (DateTime.Now - at < TimeSpan.FromMinutes(AttemptedRetryMinutes)) return true;
            guard.AttemptedDays.Remove(key);
            return false;
        }

        /// <summary>清理过期的补算登记，避免字典随日期无限增长</summary>
        private static void PruneAttempted(CalcGuard guard)
        {
            if (guard.AttemptedDays.Count < 128) return;
            DateTime expire = DateTime.Now.AddMinutes(-AttemptedRetryMinutes * 2);
            foreach (var key in guard.AttemptedDays.Where(p => p.Value < expire).Select(p => p.Key).ToList())
                guard.AttemptedDays.Remove(key);
        }

        /// <summary>把待算日期合并成连续区间，避免月初缺一天却把整个区间重算一遍</summary>
        private static List<KeyValuePair<DateTime, DateTime>> ToSegments(SortedSet<DateTime> days)
        {
            var segments = new List<KeyValuePair<DateTime, DateTime>>();
            bool has = false;
            DateTime segBgn = DateTime.MinValue, segEnd = DateTime.MinValue;
            foreach (var d in days)
            {
                if (!has)
                {
                    segBgn = segEnd = d;
                    has = true;
                }
                else if (d == segEnd.AddDays(1))
                {
                    segEnd = d;
                }
                else
                {
                    segments.Add(new KeyValuePair<DateTime, DateTime>(segBgn, segEnd));
                    segBgn = segEnd = d;
                }
            }
            if (has) segments.Add(new KeyValuePair<DateTime, DateTime>(segBgn, segEnd));
            return segments;
        }

        private static readonly object ClassNameCacheLock = new object();
        private static Dictionary<string, ClassInfo> classInfoCache;
        private static DateTime classNameCacheAt = DateTime.MinValue;

        /// <summary>
        /// 班次信息（名称 + 每段应打卡时间），10 分钟缓存；Class_No 重复时取第一条（旧实现 ToDictionary 遇重复会抛异常）。
        /// </summary>
        private Dictionary<string, ClassInfo> ClassInfoDict()
        {
            if (classInfoCache != null && (DateTime.Now - classNameCacheAt).TotalMinutes < 10) return classInfoCache;
            lock (ClassNameCacheLock)
            {
                if (classInfoCache == null || (DateTime.Now - classNameCacheAt).TotalMinutes >= 10)
                {
                    var map = new Dictionary<string, ClassInfo>(StringComparer.OrdinalIgnoreCase);
                    foreach (var c in db.KQ_Class.AsNoTracking().ToList())
                    {
                        if (string.IsNullOrEmpty(c.Class_No) || map.ContainsKey(c.Class_No)) continue;
                        map[c.Class_No] = new ClassInfo
                        {
                            ClassNo = c.Class_No,
                            ClassName = c.Class_Name,
                            Segments = BuildClassSegments(c)
                        };
                    }
                    classInfoCache = map;
                    classNameCacheAt = DateTime.Now;
                }
                return classInfoCache;
            }
        }

        /// <summary>
        /// 班次中「需要打卡」的时间段：SectN_InTime/SectN_OutTime 为空表示该段没排班；
        /// SectN_InCard/SectN_OutCard 为 0=否、1=是、2=可（CS 班次维护界面的取值），
        /// 免刷卡的方向不返回，前端就只显示当天真正要打卡的时段。
        /// </summary>
        private static List<ClassSegment> BuildClassSegments(KQ_Class c)
        {
            var list = new List<ClassSegment>();
            AddClassSegment(list, 1, c.Sect1_InTime, c.Sect1_OutTime, c.Sect1_InCard, c.Sect1_OutCard);
            AddClassSegment(list, 2, c.Sect2_InTime, c.Sect2_OutTime, c.Sect2_InCard, c.Sect2_OutCard);
            AddClassSegment(list, 3, c.Sect3_InTime, c.Sect3_OutTime, c.Sect3_InCard, c.Sect3_OutCard);
            AddClassSegment(list, 4, c.Sect4_InTime, c.Sect4_OutTime, c.Sect4_InCard, c.Sect4_OutCard);
            AddClassSegment(list, 5, c.Sect5_InTime, c.Sect5_OutTime, c.Sect5_InCard, c.Sect5_OutCard);
            return list;
        }

        private static void AddClassSegment(List<ClassSegment> list, int no,
            string inTime, string outTime, byte? inCard, byte? outCard)
        {
            if (string.IsNullOrEmpty(inTime) && string.IsNullOrEmpty(outTime)) return;   // 该段未排班
            // 只有配了时间且不是「否」的方向才需要打卡；标志为空按需要打卡处理（CS 默认是要刷）
            bool needIn = !string.IsNullOrEmpty(inTime) && inCard != 0;
            bool needOut = !string.IsNullOrEmpty(outTime) && outCard != 0;
            if (!needIn && !needOut) return;   // 该段全免刷卡，不属于「需要打卡的时间段」
            list.Add(new ClassSegment
            {
                No = no,
                InTime = inTime,
                OutTime = outTime,
                NeedIn = needIn,
                NeedOut = needOut
            });
        }

        /// <summary>考勤表日期为 varchar(10)，统一按 yyyy-MM-dd 传参</summary>
        private static string Ymd(DateTime d)
        {
            return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        /// <summary>严格解析 yyyy-MM-dd，避免 '2026-13-01' 这类值传到存储过程里 CAST 失败</summary>
        private static bool TryParseYmd(string s, out DateTime d)
        {
            return DateTime.TryParseExact((s ?? string.Empty).Trim(), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out d);
        }

        /// <summary>班次中的一段：应上班/下班时间 + 该方向是否需要打卡</summary>
        private sealed class ClassSegment
        {
            [JsonProperty("no")] public int No { get; set; }
            [JsonProperty("inTime")] public string InTime { get; set; }
            [JsonProperty("outTime")] public string OutTime { get; set; }
            [JsonProperty("needIn")] public bool NeedIn { get; set; }
            [JsonProperty("needOut")] public bool NeedOut { get; set; }
        }

        /// <summary>班次定义（KQ_Class），按 Class_No 放在响应顶层，避免每行重复下发</summary>
        private sealed class ClassInfo
        {
            [JsonProperty("classNo")] public string ClassNo { get; set; }
            [JsonProperty("className")] public string ClassName { get; set; }
            [JsonProperty("segments")] public List<ClassSegment> Segments { get; set; }
        }

        /// <summary>
        /// 每日考勤行（KQ_Daily / KQ_DailyHistory 的公共投影）。
        /// 用强类型替代原 Row(dynamic)：字段在编译期校验，不再走 DLR 运行时绑定；
        /// 打卡设备（KQ_Download.Moc_No）暂不返回，前端也不展示。
        /// </summary>
        private sealed class AttendanceRow
        {
            [JsonProperty("date")] public string Date { get; set; }
            [JsonProperty("week")] public string Week { get; set; }
            [JsonProperty("classNo")] public string ClassNo { get; set; }
            [JsonProperty("className")] public string ClassName { get; set; }
            [JsonProperty("classData")] public string ClassData { get; set; }
            [JsonProperty("in1")] public string In1 { get; set; }
            [JsonProperty("out1")] public string Out1 { get; set; }
            [JsonProperty("in2")] public string In2 { get; set; }
            [JsonProperty("out2")] public string Out2 { get; set; }
            [JsonProperty("in3")] public string In3 { get; set; }
            [JsonProperty("out3")] public string Out3 { get; set; }
            [JsonProperty("in4")] public string In4 { get; set; }
            [JsonProperty("out4")] public string Out4 { get; set; }
            [JsonProperty("in5")] public string In5 { get; set; }
            [JsonProperty("out5")] public string Out5 { get; set; }
            [JsonProperty("must")] public double? Must { get; set; }
            [JsonProperty("fact")] public double? Fact { get; set; }
            [JsonProperty("absent")] public double? Absent { get; set; }
            [JsonProperty("reason")] public string Reason { get; set; }
            [JsonProperty("leaveHour")] public double? LeaveHour { get; set; }
            [JsonProperty("leaveName")] public string LeaveName { get; set; }
            [JsonProperty("otHour")] public double? OtHour { get; set; }
            [JsonProperty("late")] public double? Late { get; set; }
            [JsonProperty("early")] public double? Early { get; set; }
            [JsonProperty("brush")] public string Brush { get; set; }
            [JsonProperty("segments")] public int Segments { get; set; }   // 当天实际打卡段数，前端据此决定是否展开多段
        }

        /// <summary>区间汇总（应出勤/实出勤/迟到/早退/缺卡/请假/加班/出勤率）</summary>
        private sealed class AttendanceSummary
        {
            [JsonProperty("mustDays")] public int MustDays { get; set; }
            [JsonProperty("factDays")] public int FactDays { get; set; }
            [JsonProperty("lateCount")] public int LateCount { get; set; }
            [JsonProperty("earlyCount")] public int EarlyCount { get; set; }
            [JsonProperty("absentCount")] public int AbsentCount { get; set; }
            [JsonProperty("leaveCount")] public int LeaveCount { get; set; }
            [JsonProperty("leaveHours")] public double LeaveHours { get; set; }
            [JsonProperty("otHours")] public double OtHours { get; set; }
            [JsonProperty("mustHours")] public double MustHours { get; set; }
            [JsonProperty("factHours")] public double FactHours { get; set; }
            [JsonProperty("rate")] public double Rate { get; set; }
        }

        private AttendanceRow ToRow(KQ_Daily d, Dictionary<string, ClassInfo> classes)
        {
            return BuildRow(classes, d.Worktime_Date, d.OfWeek, d.Class_No, d.Class_Data,
                d.Sect1_InFact, d.Sect1_OutFact, d.Sect2_InFact, d.Sect2_OutFact,
                d.Sect3_InFact, d.Sect3_OutFact, d.Sect4_InFact, d.Sect4_OutFact,
                d.Sect5_InFact, d.Sect5_OutFact,
                d.Must_Work, d.Fact_Work, d.Absent_Work, d.Reason, d.Leave_Hour, d.Leave_Name,
                d.Overtime_Hour, d.Late_Minute, d.Early_Minute, d.Brush_Data);
        }

        private AttendanceRow ToRow(KQ_DailyHistory d, Dictionary<string, ClassInfo> classes)
        {
            return BuildRow(classes, d.Worktime_Date, d.OfWeek, d.Class_No, d.Class_Data,
                d.Sect1_InFact, d.Sect1_OutFact, d.Sect2_InFact, d.Sect2_OutFact,
                d.Sect3_InFact, d.Sect3_OutFact, d.Sect4_InFact, d.Sect4_OutFact,
                d.Sect5_InFact, d.Sect5_OutFact,
                d.Must_Work, d.Fact_Work, d.Absent_Work, d.Reason, d.Leave_Hour, d.Leave_Name,
                d.Overtime_Hour, d.Late_Minute, d.Early_Minute, d.Brush_Data);
        }

        /// <summary>两张考勤表字段完全一致，抽出公共构造，避免字段映射写两遍走样</summary>
        private static AttendanceRow BuildRow(Dictionary<string, ClassInfo> classes,
            string date, string week, string classNo, string classData,
            string in1, string out1, string in2, string out2,
            string in3, string out3, string in4, string out4, string in5, string out5,
            double? must, double? fact, double? absent, string reason, double? leaveHour, string leaveName,
            double? otHour, double? late, double? early, string brush)
        {
            ClassInfo info;
            string className = classNo;
            if (classNo != null && classes != null && classes.TryGetValue(classNo, out info)
                && !string.IsNullOrEmpty(info.ClassName))
                className = info.ClassName;
            int segments = 0;
            if (!string.IsNullOrEmpty(in1) || !string.IsNullOrEmpty(out1)) segments = 1;
            if (!string.IsNullOrEmpty(in2) || !string.IsNullOrEmpty(out2)) segments = 2;
            if (!string.IsNullOrEmpty(in3) || !string.IsNullOrEmpty(out3)) segments = 3;
            if (!string.IsNullOrEmpty(in4) || !string.IsNullOrEmpty(out4)) segments = 4;
            if (!string.IsNullOrEmpty(in5) || !string.IsNullOrEmpty(out5)) segments = 5;

            return new AttendanceRow
            {
                Date = date, Week = week, ClassNo = classNo, ClassName = className, ClassData = classData,
                In1 = in1, Out1 = out1, In2 = in2, Out2 = out2,
                In3 = in3, Out3 = out3, In4 = in4, Out4 = out4, In5 = in5, Out5 = out5,
                Must = must, Fact = fact, Absent = absent, Reason = reason,
                LeaveHour = leaveHour, LeaveName = leaveName, OtHour = otHour,
                Late = late, Early = early, Brush = brush, Segments = segments
            };
        }

        // ================= 附加9：请假（时间段） =================
        [HttpGet, Route("leave/kinds")]
        public IHttpActionResult LeaveKinds()
        {
            return Ok(db.KQ_LeaveKind.Select(k => new { k.Kind_No, k.Kind_Name }).ToList());
        }

        /// <summary>已批准的请假记录（KQ_Leave，审批通过后才会有数据）</summary>
        [HttpGet, Route("leave/list")]
        public IHttpActionResult LeaveList()
        {
            var kinds = db.KQ_LeaveKind.AsNoTracking().ToDictionary(k => k.Kind_No, k => k.Kind_Name);
            return Ok(db.KQ_Leave.AsNoTracking().Where(l => l.Person_ID == Pid).OrderByDescending(l => l.Leave_Date)
                .ToList().Select(l => new
                {
                    id = l.ID_KEY,
                    kind = l.Kind_No,
                    // 类型名称：原来只返回 Kind_No（编码），前端显示成「请假（01）」
                    kindName = l.Kind_No != null && kinds.ContainsKey(l.Kind_No) ? kinds[l.Kind_No] : (l.Kind_No ?? ""),
                    date = l.Leave_Date,
                    timeBgn = l.Leave_TimeBgn,
                    timeEnd = l.Leave_TimeEnd,
                    hour = l.Leave_Hour,
                    remark = l.Remark
                }).ToList());
        }

        /// <summary>
        /// 请假申请：改为写入审批表 WX_KQ_Apply（待审批）。审批通过后才写 KQ_Leave，
        /// 避免「提交即生效」把未审批的假算进考勤；保留原路径以兼容旧版客户端。
        /// </summary>
        [HttpPost, Route("leave/submit")]
        public IHttpActionResult LeaveSubmit([FromBody] LeaveSubmitReq req)
        {
            if (req == null) return Ok(new { success = false, msg = "参数错误" });
            string msg;
            string applyNo = KqApplyHelper.SubmitLeave(db, Pid, req.kindNo, req.timeBgn, req.timeEnd, req.remark,
                string.IsNullOrEmpty(req.scene) ? "h5" : req.scene, out msg);
            if (applyNo == null) return Ok(new { success = false, msg = msg });
            return Ok(new { success = true, applyNo });
        }

        public static long GetUnix(DateTime time)
        {
            DateTime startDt = TimeZoneInfo.ConvertTime(new DateTime(1970, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), TimeZoneInfo.Local);
            //return (long)(time - startDt).TotalMilliseconds;
            return (long)(time - startDt).TotalSeconds;
        }

        // ================= 附加3：付款码/通行码从后端获取 =================
        [HttpGet, Route("scancode/payment")]
        public IHttpActionResult PaymentCode()
        {
            var p = db.ST_Person.FirstOrDefault(x => x.Person_ID == Pid);
            // 清理本人1天前的旧付款码，防止表无限增长
            var cutoff = DateTime.Now.AddDays(-1);
            var stale = db.SK_ScanCode.Where(x => x.Person_ID == Pid && x.Get_Time < cutoff).ToList();
            foreach (var oldCode in stale) db.SK_ScanCode.Remove(oldCode);
            string code = "employee;" +(p.Person_No ?? "") + ";" + GetUnix(DateTime.Now.AddSeconds(65));//1分钟有效期
             
            //'employee;' + adsPerson.FieldByName('person_no').AsString + ';' + IntToStr(toUnix(StrToDate('2099-12-31'))) + ''
            if (ConfigurationManager.AppSettings["YKT_PaymentCode"].Equals("1"))
            {
                DateTime bgntime = DateTime.Now.AddSeconds(-1 * 65);
                DateTime endtime = DateTime.Now.AddSeconds(65);
                code = JOCat.qrcode(string.IsNullOrEmpty(p.Card_No) ? 0 : uint.Parse(p.Card_No), bgntime, endtime);//YKT二维码
            }

            db.SK_ScanCode.Add(new SK_ScanCode
            {
                Moc_No = "WXH5",
                Get_Time = DateTime.Now,
                Person_ID = Pid,
                Person_No = p.Person_No,
                QR_Code = code,
                State = 0,
                pay_type = 0
            });
            db.SaveChanges();
            return Ok(new { code, expireSeconds = 60 });
        }

        /// <summary>
        /// 通行码：内容为 'employee;工号;过期时间戳'，码内有效期 65 秒，
        /// 前端按 expireSeconds=60 秒刷新（留 5 秒容差，避免展示已过期的码）。
        /// 已挂失的卡不再签发（ST_Card.Card_State ≠ 0），返回 success=false 由前端提示。
        /// </summary>
        [HttpGet, Route("scancode/pass")]
        public IHttpActionResult PassCode()
        {
            var p = db.ST_Person.FirstOrDefault(x => x.Person_ID == Pid);
            if (p == null) return Ok(new { success = false, code = "", msg = "人员信息不存在" });

            // 卡已挂失/停用则不签发；没有卡记录时保持旧行为放行，避免个别现场未建 ST_Card 时无法通行
            var card = db.ST_Card.FirstOrDefault(x => x.Person_ID == Pid);
            if (card != null && (card.Card_State ?? (byte)0) != 0)
                return Ok(new { success = false, code = "", msg = "账户已挂失，请先解除挂失后再使用通行码" });

            string code = "employee;" + (p.Person_No ?? "") + ";" + GetUnix(DateTime.Now.AddSeconds(65));//1分钟有效期
            //'employee;' + adsPerson.FieldByName('person_no').AsString + ';' + IntToStr(toUnix(StrToDate('2099-12-31'))) + ''
            if (ConfigurationManager.AppSettings["YKT_PaymentCode"].Equals("1"))
            {
                DateTime bgntime = DateTime.Now.AddSeconds(-1 * 65);
                DateTime endtime = DateTime.Now.AddSeconds(65);
                code = JOCat.qrcode(string.IsNullOrEmpty(p.Card_No) ? 0 : uint.Parse(p.Card_No), bgntime, endtime);//YKT二维码
            }
            return Ok(new { success = true, code, expireSeconds = 60 });
        }

        // ================= 附加12：人脸采集（自动审核+压缩存ST_PersonPhoto） =================
        /// <summary>
        /// 人脸采集：上传后自动审核（分辨率 / 亮度 / 内容有效性 / 能否识别到人脸 / 人脸朝向是否正立），
        /// 不限定竖版或正面版式，但人脸不得横向、倒置或偏转超过 20°；
        /// 审核通过则压缩至 80K 以下后写入 ST_PersonPhoto（无记录新增、有记录覆盖 Photo/id_photo/update_time）。
        /// 返回 { success, approved, size }；未通过返回 { success:false, approved:false, reason }。
        /// </summary>
        [HttpPost, Route("face/upload")]
        public IHttpActionResult FaceUpload([FromBody] FaceUploadReq req)
        {
            if (req == null || string.IsNullOrEmpty(req.photo)) return BadRequest("缺少照片");

            byte[] raw;
            try
            {
                string base64 = req.photo;
                int idx = base64.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
                raw = Convert.FromBase64String(idx >= 0 ? base64.Substring(idx + 7) : base64);
                // 大于 80K 时压缩到 80K 以下（未超限的 JPEG 原样保存）
                raw = CompressUnder80K(raw);
            }
            catch { return Ok(new { success = false, approved = false, reason = "照片格式不正确，无法解析" }); }

            string reason;
            if (!FaceReview(raw, out reason))
                return Ok(new { success = false, approved = false, reason = reason });

            
            byte[] photo = raw;

            var fp = db.ST_PersonPhoto.FirstOrDefault(x => x.Person_ID == Pid);
            if (fp == null) { fp = new ST_PersonPhoto { Person_ID = Pid }; db.ST_PersonPhoto.Add(fp); }
            fp.Photo = photo;
            fp.id_photo = photo;
            fp.update_time = DateTime.Now;
            db.SaveChanges();

            return Ok(new { success = true, approved = true, size = photo.Length });
        }

        /// <summary>人脸照片上限：80K（81920 字节）</summary>
        private const int FacePhotoMaxBytes = 80 * 1024;

        /// <summary>是否 JPEG（FF D8 FF），用于判断未超限照片是否可直接沿用、避免无谓二次压缩</summary>
        private static bool IsJpeg(byte[] raw)
        {
            return raw != null && raw.Length > 3 && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF;
        }

        /// <summary>
        /// 自动审核：过小/无法解析/分辨率低/过暗过曝/内容空白/未检测到人脸/人脸朝向不合格 直接驳回；
        /// 不再限制竖版、正面等版式（宽高比不参与判定），但要求照片中的人脸正立：
        /// 横向（±90°）、倒置（180°）或偏转超过 20° 一律驳回，与前端检查项口径一致。
        /// 通过则进入压缩落库环节，无人工介入。
        /// </summary>
        private bool FaceReview(byte[] img, out string reason)
        {
            reason = null;
            if (img == null || img.Length < 2 * 1024) { reason = "照片过小或不是有效图片"; return false; }
            try
            {
                using (var ms = new MemoryStream(img))
                using (var bmp = new Bitmap(ms))
                {
                    if (bmp.Width < 200 || bmp.Height < 200) { reason = "分辨率过低（需≥200×200）"; return false; }
                    using (var small = new Bitmap(bmp, 32, 32))
                    {
                        double sum = 0; var vals = new double[1024]; int i = 0;
                        for (int y = 0; y < 32; y++)
                            for (int x = 0; x < 32; x++)
                            { double v = small.GetPixel(x, y).GetBrightness(); vals[i++] = v; sum += v; }
                        double avg = sum / 1024, sq = 0;
                        foreach (var v in vals) sq += (v - avg) * (v - avg);
                        double std = Math.Sqrt(sq / 1024);
                        if (avg < 0.15 || avg > 0.92) { reason = "光线过暗或过曝，请重新拍摄"; return false; }
                        if (std < 0.02) { reason = "照片内容无效（可能为空白/纯色图）"; return false; }
                    }
                    // 核心判定：照片中必须能检测到人脸（pico 级联，与 H5/小程序端同一套参数）。
                    // 姿态判定把图按候选朝向旋转后复检：任一朝向检出即视为「有人脸」；
                    // 若最优朝向不是 0°（横向 ±90° / 倒置 180° / 偏转超过 20°）则驳回。
                    // 判定口径与前端「人脸检测」「人脸姿态」两项检查完全一致。
                    PicoDetector.PoseResult pose = PicoDetector.Pose(bmp);
                    if (!PicoDetector.HasFace(bmp) && !pose.Detected)
                    {
                        reason = "未检测到人脸，请确保面部正对镜头、光线充足、无遮挡后重新拍摄";
                        return false;
                    }
                    if (pose.Detected && !pose.Ok)
                    {
                        bmp.Save(Path.Combine(HostingEnvironment.MapPath("~/Logs"),DateTime.Now.ToString("yyyyMMddHHmmss")+".jpg"));
                        reason = pose.Pose == "sideways"
                            ? PicoDetector.PoseReasonSideways
                            : pose.Pose == "upside-down"
                                ? PicoDetector.PoseReasonUpsideDown
                                : PicoDetector.PoseReasonTilted;
                        return false;
                    }
                }
            }
            catch { reason = "无法解析图片，请上传JPG/PNG格式"; return false; }
            return true;
        }

        /// <summary>
        /// 压缩到 80K 以下：先按长边逐级缩小，再逐级降低 JPEG 质量，直至体积达标；
        /// 已超限的图片必然走到缩放/降质分支，保证落库体积 &lt; 80K。
        /// </summary>
        private byte[] CompressUnder80K(byte[] raw)
        {
            if (raw == null || raw.Length == 0) return raw;
            if (raw.Length <= FacePhotoMaxBytes && IsJpeg(raw)) return raw;
            try
            {
                using (var ms = new MemoryStream(raw))
                using (var bmp = new Bitmap(ms))
                {
                    ApplyExifOrientation(bmp); // 关键：先把方向应用到像素

                    int[] longSides = { 1080, 720, 480, 320, 240 };
                    foreach (int side in longSides)
                    {
                        byte[] c = EncodeJpegScaled(bmp, side, 80);
                        if (c != null && c.Length < FacePhotoMaxBytes) return c;
                    }
                    int[] qualities = { 90, 80, 70, 60, 50, 40, 30, 20 };
                    foreach (int q in qualities)
                    {
                        byte[] c = EncodeJpegScaled(bmp, 480, q);
                        if (c != null && c.Length < FacePhotoMaxBytes) return c;
                    }
                    return EncodeJpegScaled(bmp, 240, 15) ?? raw;
                }
            }
            catch { return raw; }
        }

        /// <summary>按长边上限等比缩放并编码 JPEG（质量为 1-100）</summary>
        private static byte[] EncodeJpegScaled(Bitmap src, int maxLongSide, long quality)
        {
            int longSide = Math.Max(src.Width, src.Height);
            double scale = longSide > maxLongSide ? (double)maxLongSide / longSide : 1.0;
            int nw = Math.Max(1, (int)Math.Round(src.Width * scale));
            int nh = Math.Max(1, (int)Math.Round(src.Height * scale));

            using (var bmp = new Bitmap(nw, nh))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.Clear(Color.White); // 透明底转为白底，避免 JPEG 黑块
                    g.DrawImage(src, 0, 0, nw, nh);
                }
                var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
                using (var outMs = new MemoryStream())
                {
                    if (codec != null)
                    {
                        var ep = new EncoderParameters(1);
                        ep.Param[0] = new EncoderParameter(Encoder.Quality, quality);
                        bmp.Save(outMs, codec, ep);
                    }
                    else
                    {
                        bmp.Save(outMs, ImageFormat.Jpeg);
                    }
                    return outMs.ToArray();
                }
            }
        }

        private static void ApplyExifOrientation(Bitmap bmp)
        {
            const int OrientationId = 0x0112;

            if (!bmp.PropertyIdList.Contains(OrientationId)) return;

            var prop = bmp.GetPropertyItem(OrientationId);
            if (prop?.Value == null || prop.Value.Length < 2) return;

            int orientation = BitConverter.ToUInt16(prop.Value, 0);

            switch (orientation)
            {
                case 2:
                    bmp.RotateFlip(RotateFlipType.RotateNoneFlipX);
                    break;
                case 3:
                    bmp.RotateFlip(RotateFlipType.Rotate180FlipNone);
                    break;
                case 4:
                    bmp.RotateFlip(RotateFlipType.RotateNoneFlipY);
                    break;
                case 5:
                    bmp.RotateFlip(RotateFlipType.Rotate90FlipX);
                    break;
                case 6:
                    bmp.RotateFlip(RotateFlipType.Rotate90FlipNone);
                    break;
                case 7:
                    bmp.RotateFlip(RotateFlipType.Rotate270FlipX);
                    break;
                case 8:
                    bmp.RotateFlip(RotateFlipType.Rotate270FlipNone);
                    break;
            }

            try
            {
                bmp.RemovePropertyItem(OrientationId);
            }
            catch
            {
                // 忽略
            }
        }

        /// <summary>
        /// 附加12：人脸采集状态（按 ST_PersonPhoto 是否有记录判定——有记录即“已通过”，未找到记录即“未采集”）
        /// 供 MicroH5 / MicroH5-miniprogram 进入人脸采集页时查询，photo 以 data URL 形式一并返回便于直接展示
        /// </summary>
        [HttpGet, Route("face/status")]
        public IHttpActionResult FaceStatus()
        {
            var fp = db.ST_PersonPhoto.FirstOrDefault(x => x.Person_ID == Pid);
            if (fp == null)
                return Ok(new { collected = false, status = "none", hasPhoto = false, photo = "", updateTime = "" });

            // Photo 为主照片，id_photo 为采集时的证件照副本；两者都由上传接口写入，取有值的一个
            byte[] bytes = (fp.Photo != null && fp.Photo.Length > 0) ? fp.Photo : fp.id_photo;
            bool hasPhoto = bytes != null && bytes.Length > 0;
            return Ok(new
            {
                collected = true,
                status = "approved",
                hasPhoto = hasPhoto,
                photo = hasPhoto ? "data:image/jpeg;base64," + Convert.ToBase64String(bytes) : "",
                updateTime = fp.update_time.HasValue ? fp.update_time.Value.ToString("yyyy-MM-dd HH:mm") : ""
            });
        }

        /// <summary>附加12：读取本人已采集的人脸照片（二进制返回，用法同 canteen/photo/{id}）</summary>
        [HttpGet, Route("face/photo")]
        public IHttpActionResult FacePhoto()
        {
            var fp = db.ST_PersonPhoto.FirstOrDefault(x => x.Person_ID == Pid);
            if (fp == null) return NotFound();

            byte[] bytes = (fp.Photo != null && fp.Photo.Length > 0) ? fp.Photo : fp.id_photo;
            if (bytes == null || bytes.Length == 0) return NotFound();

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromHours(1) };

            return ResponseMessage(response);
        }

        

        // ================= 附加13：食堂/菜品/订餐 =================
        /// <summary>
        /// 就餐区域（菜谱页的“食堂”筛选）。
        /// XF_Area 是通用区域表（含南大门、东模具库、超市等），不能整表返回给菜谱页，
        /// 否则界面会冒出“食堂购物 / 南大门”这类与就餐无关的选项。
        /// 规则：只返回食堂类区域（Area_No 前缀 SF）且该区域在 XF_WareInWeek 里确有菜谱；
        /// 若都没有菜谱（还没排菜），回退返回全部 SF 区域，避免下拉为空。
        /// </summary>
        [HttpGet, Route("canteen/areas")]
        public IHttpActionResult Areas()
        {
            var sfAreas = db.XF_Area.Where(a => a.Area_No.StartsWith("SF")).ToList();
            var withMenu = db.XF_WareInWeek.Select(w => w.Area_No).Distinct().ToList();

            var list = sfAreas.Where(a => withMenu.Contains(a.Area_No)).ToList();
            if (list.Count == 0) list = sfAreas;

            return Ok(list.Select(a => new { a.Area_No, a.Area_Name }).ToList());
        }

        /// <summary>
        /// 餐别列表：SF_Repast 与 DC_Repast 通过 Repast_No 关联。
        /// DC_Repast 提供订餐规则：Can_Order=1 允许订餐（=0 不允许）；
        /// Order_Days 需提前预定的天数 + End_Time 截止时间
        ///（例：Order_Days=1、End_Time=12:00 → 需在前一天 12:00 前预定）。
        /// 没有 DC_Repast 记录的餐别视为「未配置订餐规则」，保持旧的默认可订行为（hasRule=false）。
        /// </summary>
        [HttpGet, Route("canteen/repasts")]
        public IHttpActionResult Repasts()
        {
            DateTime now = DateTime.Now;
            var rules = new Dictionary<string, DC_Repast>();
            foreach (var d in db.DC_Repast.ToList())
                if (!string.IsNullOrEmpty(d.Repast_No) && !rules.ContainsKey(d.Repast_No)) rules[d.Repast_No] = d;

            var rows = db.SF_Repast.ToList().Select(r =>
            {
                DC_Repast dc=new DC_Repast();
                bool has = !string.IsNullOrEmpty(r.Repast_No) && rules.TryGetValue(r.Repast_No, out dc);
                RepastRule rule = BuildRepastRule(has ? dc : null, now);
                return new
                {
                    r.Repast_No,
                    r.Repast_Name,
                    r.Bgn_Time,
                    r.End_Time,
                    r.Price,
                    // 是否配置了订餐规则（DC_Repast 有记录）
                    hasRule = has,
                    // Can_Order：1 允许订餐，0 不允许订餐
                    canOrder = rule.CanOrder,
                    // Order_Days：需提前预定的天数
                    orderDays = rule.OrderDays,
                    // DC_Repast.End_Time：订餐截止时间（不是 SF_Repast 的供应结束时间）
                    dcEndTime = rule.EndTime,
                    // 按当前时间算出的最晚可订用餐日期与对应截止时刻（空串=已无可订日期）
                    latestOrderDate = rule.LatestOrderDate.HasValue ? rule.LatestOrderDate.Value.ToString("yyyy-MM-dd") : "",
                    latestDeadlineText = rule.LatestDeadline.HasValue ? rule.LatestDeadline.Value.ToString("yyyy-MM-dd HH:mm") : "",
                    deadlineTip = rule.DeadlineTip
                };
            }).ToList();
            return Ok(rows);
        }

        /// <summary>
        /// 每日菜品：XF_WareInWeek（Ware_Week 周一=1..周日=7）+ 餐别 + 食堂（原生 SQL，兼容后加列 Area_No/Order_Copies）。
        /// 剩余份数 = XF_WareInWeek.Order_Copies − 已预定的份数（DC_OrderDataSub / SF_OrderDataSub 按 Ware_ID 汇总，
        /// 只统计「今天及以后用餐」的订单，并与当前周几匹配）；Order_Copies 为空表示不限量，remainCopies 返回 -1。
        /// </summary>
        [HttpGet, Route("canteen/menu")]
        public IHttpActionResult Menu(int week, string repastNo, string areaNo, string date = "")
        {
            string sql = @"
                SELECT i.Ware_ID AS Ware_ID, i.Ware_Name AS Ware_Name, i.Ware_Price AS Ware_Price, i.Ware_Unit AS Ware_Unit,
                       t.Type_Name AS Type_Name, w.Remark AS Remark, w.Order_Copies AS Order_Copies,
                       CAST(CASE WHEN EXISTS(SELECT 1 FROM XF_WareInfoPhoto ph WHERE ph.Ware_ID = i.Ware_ID) THEN 1 ELSE 0 END AS bit) AS HasPhoto
                FROM XF_WareInWeek w
                JOIN XF_WareInfo i ON i.Ware_ID = w.Ware_ID
                LEFT JOIN XF_WareType t ON t.Type_No = i.Ware_Type
                WHERE w.Ware_Week = @week AND w.Repast_No = @repastNo
                  AND (@areaNo = '' OR ISNULL(w.Area_No, '') = @areaNo)";
            var rows = db.Database.SqlQuery<MenuRow>(sql,
                new SqlParameter("@week", week),
                new SqlParameter("@repastNo", repastNo ?? ""),
                new SqlParameter("@areaNo", areaNo ?? "")).ToList();

            // 已预定份数（同一餐别 + 同一周几），用于扣减剩余
            var ordered = OrderedCopies(repastNo, week);

            // 餐别订餐规则（Can_Order / Order_Days / End_Time）
            DC_Repast dcRule = db.DC_Repast.FirstOrDefault(x => x.Repast_No == repastNo);
            DateTime od;
            bool hasDate = DateTime.TryParse(date, out od);
            string tip;
            bool canOrder = CheckRepastCanOrder(dcRule, hasDate ? od : DateTime.Today, DateTime.Now, out tip);

            return Ok(rows.Select(x =>
            {
                int used;
                if (!ordered.TryGetValue(x.Ware_ID, out used)) used = 0;
                int remain = x.Order_Copies.HasValue ? Math.Max(0, x.Order_Copies.Value - used) : -1;
                return new
                {
                    wareId = x.Ware_ID,
                    wareName = x.Ware_Name,
                    price = x.Ware_Price,
                    unit = x.Ware_Unit,
                    typeName = x.Type_Name ?? "",
                    remark = x.Remark,
                    // 总量（XF_WareInWeek.Order_Copies），null=不限量
                    orderCopies = x.Order_Copies,
                    // 已预定份数
                    orderedCopies = used,
                    // 剩余份数，-1 表示不限量
                    remainCopies = remain,
                    // 该餐别当前是否还可订（Can_Order + 是否已过截止时间）
                    canOrder,
                    orderTip = tip,
                    photo = x.HasPhoto ? "/api/m/canteen/photo/" + x.Ware_ID : ""   // 空则前端用默认图
                };
            }).ToList());
        }

        /// <summary>
        /// 今日菜谱（首页用）：XF_WareInWeek 优先按 Ware_Date=今日 精确匹配，无记录时回退按 Ware_Week（周一=1..周日=7）匹配；
        /// 餐别名称取 SF_Repast，食堂名称取 XF_Area，菜品取 XF_WareInfo，菜品类别取 XF_WareType。
        /// </summary>
        [HttpGet, Route("canteen/today")]
        public IHttpActionResult TodayMenu(string areaNo = "")
        {
            DateTime today = DateTime.Now.Date;
            int week = ((int)today.DayOfWeek + 6) % 7 + 1;          // 周一=1 .. 周日=7
            string weekText = "周" + "一二三四五六日"[week - 1];
            string now = DateTime.Now.ToString("HH:mm");

            // 餐别：优先当前时间所在餐别，其次即将开始的餐别，最后取第一个
            var repasts = db.SF_Repast.OrderBy(r => r.Bgn_Time).ToList();
            var repast = repasts.FirstOrDefault(r => (r.Bgn_Time ?? "").CompareTo(now) <= 0 && (r.End_Time ?? "").CompareTo(now) >= 0)
                      ?? repasts.FirstOrDefault(r => (r.Bgn_Time ?? "").CompareTo(now) > 0)
                      ?? repasts.FirstOrDefault();

            // 食堂：未指定时必须挑「食堂类且有菜谱」的区域。
            // 原来直接 XF_Area.FirstOrDefault() 会取到 MJ01（南大门）→ 按该区域查菜谱永远 0 条，
            // 首页“今日菜谱”因此长期为空，副标题还会显示“南大门”。
            XF_Area area;
            if (!string.IsNullOrEmpty(areaNo))
            {
                area = db.XF_Area.FirstOrDefault(a => a.Area_No == areaNo) ?? db.XF_Area.FirstOrDefault();
            }
            else
            {
                var menuAreas = db.XF_WareInWeek.Select(w => w.Area_No).Distinct().ToList();
                var sfAreas = db.XF_Area.Where(a => a.Area_No.StartsWith("SF")).ToList();
                area = sfAreas.FirstOrDefault(a => menuAreas.Contains(a.Area_No))   // 有菜谱的食堂优先
                    ?? sfAreas.FirstOrDefault()                                     // 任一食堂
                    ?? db.XF_Area.FirstOrDefault();                                 // 兜底
            }

            string rNo = repast != null ? (repast.Repast_No ?? "") : "";
            string aNo = area != null ? (area.Area_No ?? "") : "";

            // 优先按 Ware_Date 精确匹配今日；无记录则回退按 Ware_Week 匹配
            //var rows = QueryToday(today, week, rNo, aNo, true);
            //bool byDate = rows.Count > 0;
            //if (!byDate) rows = QueryToday(today, week, rNo, aNo, false);
            bool byDate = false;
            var rows = QueryToday(today, week, rNo, aNo, false);

            // 剩余份数：Order_Copies − 已预定份数（同一餐别 + 同一周几、今天及以后用餐的订单）
            var ordered = OrderedCopies(rNo, week);

            // 餐别订餐规则（DC_Repast.Can_Order / Order_Days / End_Time）
            var dcRule = db.DC_Repast.FirstOrDefault(x => x.Repast_No == rNo);
            string tip;
            bool canOrder = CheckRepastCanOrder(dcRule, today, DateTime.Now, out tip);
            var rule = BuildRepastRule(dcRule, DateTime.Now);

            return Ok(new
            {
                date = today.ToString("yyyy-MM-dd"),
                week,
                weekText,
                areaNo = aNo,
                areaName = area != null ? (area.Area_Name ?? "") : "",
                repastNo = rNo,
                repastName = repast != null ? (repast.Repast_Name ?? "") : "",
                timeRange = repast != null ? (repast.Bgn_Time ?? "") + "-" + (repast.End_Time ?? "") : "",
                byDate,
                canOrder,
                orderDays = rule.OrderDays,
                dcEndTime = rule.EndTime,
                latestOrderDate = rule.LatestOrderDate.HasValue ? rule.LatestOrderDate.Value.ToString("yyyy-MM-dd") : "",
                latestDeadlineText = rule.LatestDeadline.HasValue ? rule.LatestDeadline.Value.ToString("yyyy-MM-dd HH:mm") : "",
                orderTip = tip,
                dishes = rows.Select(x =>
                {
                    int used;
                    if (!ordered.TryGetValue(x.Ware_ID, out used)) used = 0;
                    return new
                    {
                        wareId = x.Ware_ID,
                        name = x.Ware_Name,
                        price = x.Ware_Price,
                        unit = x.Ware_Unit ?? "",
                        typeName = x.Type_Name ?? "",
                        remark = x.Remark ?? "",
                        orderCopies = x.Order_Copies,
                        orderedCopies = used,
                        // 剩余份数，-1 表示不限量
                        remainCopies = x.Order_Copies.HasValue ? Math.Max(0, x.Order_Copies.Value - used) : -1
                    };
                }).ToList()
            });
        }

        private List<TodayMenuRow> QueryToday(DateTime today, int week, string repastNo, string areaNo, bool byDate)
        {
            string sql = @"
                SELECT i.Ware_ID AS Ware_ID, i.Ware_Name AS Ware_Name, i.Ware_Price AS Ware_Price, i.Ware_Unit AS Ware_Unit,
                       t.Type_Name AS Type_Name, w.Remark AS Remark, w.Order_Copies AS Order_Copies
                FROM XF_WareInWeek w
                JOIN XF_WareInfo i ON i.Ware_ID = w.Ware_ID
                LEFT JOIN XF_WareType t ON t.Type_No = i.Ware_Type
                WHERE ((@byDate = 1 AND CAST(w.Ware_Date AS DATE) = @today)
                    OR (@byDate = 0 AND w.Ware_Week = @week))
                  AND ISNULL(w.Repast_No, '') = @repastNo
                  AND (@areaNo = '' OR ISNULL(w.Area_No, '') = @areaNo)
                ORDER BY t.Type_Name, i.Ware_Name";
            return db.Database.SqlQuery<TodayMenuRow>(sql,
                new SqlParameter("@byDate", byDate ? 1 : 0),
                new SqlParameter("@today", today),
                new SqlParameter("@week", week),
                new SqlParameter("@repastNo", repastNo ?? ""),
                new SqlParameter("@areaNo", areaNo ?? "")).ToList();
        }


        [HttpGet, Route("canteen/photo/{id}")]
        public IHttpActionResult Photo(int id)
        {
            var ph = db.XF_WareInfoPhoto.FirstOrDefault(x => x.Ware_ID == id);
            if (ph == null || ph.Photo == null || ph.Photo.Length == 0)
                return NotFound();

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(ph.Photo)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            // 若希望浏览器缓存，可设置 Cache-Control
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromHours(1) };

            return ResponseMessage(response);
        }

        /// <summary>
        /// 订餐：DC.Solution=1 订餐扣款(DC_OrderData+DC_OrderDataSub+XF_Consume)；=0 消费扣款(SF_OrderData+SF_OrderDataSub，取餐才扣)。
        /// 提交前按 DC_Repast 规则校验：
        ///   ① Can_Order=0 → 该餐别未开放订餐；
        ///   ② 已过 Order_Days/End_Time 截止时间 → 拒绝；
        ///   ③ 按菜品逐项校验剩余份数（Order_Copies − 已预定份数），超出即拒绝。
        /// </summary>
        [HttpPost, Route("canteen/order")]
        public IHttpActionResult Order([FromBody] OrderReq req)
        {
            if (req == null || req.items == null || req.items.Count == 0) return BadRequest("未选择菜品");

            DateTime now = DateTime.Now;
            DateTime orderDate;
            if (!DateTime.TryParse(req.orderDate, out orderDate))
                return Ok(new { success = false, msg = "用餐日期不正确" });
            orderDate = orderDate.Date;

            // ---- ① ② 餐别订餐规则：Can_Order / Order_Days + End_Time 截止时间 ----
            var dcRule = db.DC_Repast.FirstOrDefault(x => x.Repast_No == req.repastNo);
            string ruleTip;
            if (!CheckRepastCanOrder(dcRule, orderDate, now, out ruleTip))
                return Ok(new { success = false, msg = ruleTip });

            // ---- ③ 剩余份数校验 ----
            int week = WeekOf(orderDate);
            var ordered = OrderedCopies(req.repastNo, week);
            // 本次各菜品合计份数
            var want = new Dictionary<int, int>();
            foreach (var it in req.items)
            {
                if (it.wareId <= 0 || it.copies <= 0) continue;
                int cur;
                want.TryGetValue(it.wareId, out cur);
                want[it.wareId] = cur + it.copies;
            }
            foreach (var kv in want)
            {
                int limit;
                if (!TryGetWareLimit(kv.Key, req.repastNo, week, req.areaNo, out limit)) continue; // 未配置份数=不限量
                int used;
                ordered.TryGetValue(kv.Key, out used);
                if (used + kv.Value > limit)
                {
                    var wareName = db.XF_WareInfo.Where(x => x.Ware_ID == kv.Key).Select(x => x.Ware_Name).FirstOrDefault() ?? "";
                    return Ok(new
                    {
                        success = false,
                        msg = string.Format("「{0}」剩余份数不足：仅剩 {1} 份，本次需要 {2} 份", wareName, Math.Max(0, limit - used), kv.Value)
                    });
                }
            }

            var p = db.ST_Person.FirstOrDefault(x => x.Person_ID == Pid);
            var card = db.ST_Card.FirstOrDefault(x => x.Person_ID == Pid);
            decimal total = req.items.Sum(it => it.price * it.copies);
            string mode = OrderMode();
            string orderNo = (mode == "1" ? "DC" : "SF") + now.ToString("yyyyMMddHHmmss") + Pid;
            // Is_WareOrder=1 按菜品订餐（明细落 Sub 表）；=0 按餐别订套餐（只记 copies 份数）
            bool isWareOrder = req.items.Any(it => it.wareId > 0);
            int? copies = isWareOrder ? null : (int?)Math.Max(1, req.items.Sum(it => it.copies));
            if (mode == "1")
            {
                if (card == null || card.Card_Balance < total) return Ok(new { success = false, msg = "卡余额不足" });
                decimal before = card.Card_Balance;
                card.Card_Balance = before - total;
                card.Update_Time = now;
                db.DC_OrderData.Add(new DC_OrderData
                {
                    Person_ID = Pid, Order_Date = req.orderDate, Order_Time = now,
                    Repast_No = req.repastNo, Moc_No_DC = "WXH5", Data_Type = 0,
                    Order_Fund = total, Order_BeforeFund = before, Is_WareOrder = isWareOrder,
                    Order_No = orderNo, copies = copies
                });
                foreach (var it in req.items)
                {
                    if (it.wareId <= 0) continue;
                    db.DC_OrderDataSub.Add(new DC_OrderDataSub
                    {
                        Ware_ID = it.wareId, Order_No = orderNo, Ware_Copies = it.copies,
                        Ware_Price = it.price, Ware_BeforeFund = card.Card_Balance + total,
                        Ware_Fund = it.price * it.copies
                    });
                }
                db.XF_Consume.Add(new XF_Consume
                {
                    Person_ID = Pid, System_No = req.areaNo ?? "", Consume_Mode = 20, Consume_Time = now,
                    Consume_Fund = total, Before_Fund = before, Repast_No = req.repastNo, MOC_No = "WXH5",
                    COM_No = orderNo,     // COM_No 为订单号
                    Card_Balance = card.Card_Balance, Data_Type = 0, Remark = "微信订餐扣款", OrderID = orderNo
                });
            }
            else
            {
                db.SF_OrderData.Add(new SF_OrderData
                {
                    Person_ID = Pid, Card_No = p != null ? p.Card_No : "", Order_date = req.orderDate,
                    Repast_No = req.repastNo, Moc_No = "WXH5", Note = "微信订餐", Order_Time = now,
                    Order_Fund = total, Order_BeforeFund = card != null ? card.Card_Balance : 0,
                    Is_WareOrder = isWareOrder, Order_No = orderNo, copies = copies
                });
                foreach (var it in req.items)
                {
                    if (it.wareId <= 0) continue;
                    db.SF_OrderDataSub.Add(new SF_OrderDataSub
                    {
                        Ware_ID = it.wareId, Order_No = orderNo, Ware_Copies = it.copies,
                        Ware_Price = it.price, Ware_BeforeFund = card != null ? card.Card_Balance : 0,
                        Ware_Fund = it.price * it.copies
                    });
                }
            }
            db.SaveChanges();
            // 站内消息：订餐成功
            MobileMessageService.Push(Pid, "order", "订餐成功",
                string.Format("{0} 订餐成功，共 {1:0.00} 元（{2}，单号 {3}）",
                    req.orderDate, total, mode == "1" ? "订餐扣款" : "消费扣款", orderNo));
            return Ok(new { success = true, orderNo, total, mode });
        }

        /// <summary>
        /// 订餐记录报表：按 ST_SysParam.Param_Code='DC.Solution' 分流
        ///   =1 订餐扣款 → DC_OrderData + DC_OrderDataSub
        ///   =0 消费扣款 → SF_OrderData + SF_OrderDataSub
        /// 餐别名称取 SF_Repast.Repast_Name；Is_WareOrder=1 时菜品明细取 Sub 表
        ///（Ware_ID 关联 XF_WareInfo.Ware_Name，Ware_Price 单价，Ware_Copies 份数）。
        ///
        /// 时间区间有两种口径，由 byMealDate 决定：
        ///   byMealDate=false（默认）→ 按「下单时间 Order_Time」过滤。
        ///       下单动作发生在过去，而「用餐日期」通常是未来日期，按用餐日期过滤会把刚下的订单排除掉。
        ///   byMealDate=true → 按「用餐日期 Order_Date/Order_date」过滤（yyyy-MM-dd 字符串比较），
        ///       用于「待用餐」视图：查今天及以后要吃的餐。end 传空表示不限上限。
        /// </summary>
        [HttpGet, Route("canteen/myorders")]
        public IHttpActionResult MyOrders(string bgn = "", string end = "", bool byMealDate = false)
        {
            string mode = OrderMode();
            var repasts = db.SF_Repast.ToDictionary(r => r.Repast_No, r => r.Repast_Name);
            var wareNames = db.XF_WareInfo.ToDictionary(w => w.Ware_ID, w => w.Ware_Name);
            var list = new List<object>();

            // 区间按下单时间闭区间处理（起止当天都包含）；bgn/end 均为空表示不限
            DateTime? dtBgn = ParseDay(bgn);
            DateTime? dtEnd = ParseDay(end);
            // 关键：AddDays 在 lambda 外计算，避免 EF 翻译失败
            DateTime dtBgnVal = dtBgn ?? DateTime.MinValue;                                 // 仅 HasValue 时使用
            DateTime dtEndExcl = dtEnd.HasValue ? dtEnd.Value.AddDays(1) : DateTime.MaxValue; // 开区间右端点
            // 用餐日期口径（字符串 yyyy-MM-dd，字典序比较即日期序）
            string mealBgn = dtBgn.HasValue ? dtBgn.Value.ToString("yyyy-MM-dd") : null;
            string mealEnd = dtEnd.HasValue ? dtEnd.Value.ToString("yyyy-MM-dd") : null;
            if (mode == "1")
            {
                var q = db.DC_OrderData.Where(o => o.Person_ID == Pid);
                if (byMealDate)
                {
                    //if (mealBgn != null) q = q.Where(o => o.Order_Date >= mealBgn);
                    //if (mealEnd != null) q = q.Where(o => o.Order_Date <= mealEnd);
                    if (mealBgn != null) q = q.Where(o => string.Compare(o.Order_Date, mealBgn) >= 0);
                    if (mealEnd != null) q = q.Where(o => string.Compare(o.Order_Date, mealEnd) <= 0);
                }
                else
                {
                    if (dtBgn.HasValue) q = q.Where(o => o.Order_Time >= dtBgnVal);
                    if (dtEnd.HasValue) q = q.Where(o => o.Order_Time < dtEndExcl);
                }
                var orders = q.OrderByDescending(o => o.Order_Time).ToList();
                // 先把订单号提取为 string 集合，再用 Contains 让 EF 翻译成 SQL IN
                var orderNos = orders.Select(o => o.Order_No)
                                     .Where(n => !string.IsNullOrEmpty(n))
                                     .Distinct()
                                     .ToList();

                var subs = db.DC_OrderDataSub
                    .Where(s => orderNos.Contains(s.Order_No))
                    .ToList()
                    .GroupBy(s => s.Order_No)
                    .ToDictionary(g => g.Key,
                                  g => g.Select(s => Dish(s.Ware_ID, s.Ware_Price, s.Ware_Copies, wareNames)).ToList());
                foreach (var o in orders)
                {
                    List<object> dishes;
                    if (!subs.TryGetValue(o.Order_No ?? "", out dishes)) dishes = new List<object>();
                    list.Add(new
                    {
                        orderNo = o.Order_No,
                        orderDate = o.Order_Date,
                        orderTime = o.Order_Time,
                        repastNo = o.Repast_No,
                        repastName = RepastName(o.Repast_No, repasts),
                        amount = o.Order_Fund ?? 0,
                        isWareOrder = o.Is_WareOrder,
                        copies = o.copies,
                        mode = "订餐扣款",
                        modeValue = mode,
                        // DC_OrderData.Data_Type：0 已订餐，1 已取餐
                        dataType = o.Data_Type,
                        status = o.Data_Type == 1 ? "已取餐" : "已订餐",
                        consumeTime = o.Consume_Time,
                        dishes = dishes
                    });
                }
            }
            else
            {
                var q = db.SF_OrderData.Where(o => o.Person_ID == Pid);
                if (byMealDate)
                {
                    //if (mealBgn != null) q = q.Where(o => o.Order_date >= mealBgn);
                    //if (mealEnd != null) q = q.Where(o => o.Order_date <= mealEnd);
                    if (mealBgn != null) q = q.Where(o => string.Compare(o.Order_date, mealBgn) >= 0);
                    if (mealEnd != null) q = q.Where(o => string.Compare(o.Order_date, mealEnd) <= 0);
                }
                else
                {
                    if (dtBgn.HasValue) q = q.Where(o => o.Order_Time >= dtBgnVal);
                    if (dtEnd.HasValue) q = q.Where(o => o.Order_Time < dtEndExcl);
                }
                var orders = q.OrderByDescending(o => o.Order_Time).ToList();
                var orderNos = orders.Select(o => o.Order_No)
                     .Where(n => !string.IsNullOrEmpty(n))
                     .Distinct()
                     .ToList();

                var subs = db.SF_OrderDataSub
                    .Where(s => orderNos.Contains(s.Order_No))
                    .ToList()
                    .GroupBy(s => s.Order_No)
                    .ToDictionary(g => g.Key,
                                  g => g.Select(s => Dish(s.Ware_ID, s.Ware_Price, s.Ware_Copies, wareNames)).ToList());
                foreach (var o in orders)
                {
                    List<object> dishes;
                    if (!subs.TryGetValue(o.Order_No ?? "", out dishes)) dishes = new List<object>();
                    list.Add(new
                    {
                        orderNo = o.Order_No,
                        orderDate = o.Order_date,
                        orderTime = o.Order_Time,
                        repastNo = o.Repast_No,
                        repastName = RepastName(o.Repast_No, repasts),
                        amount = o.Order_Fund ?? 0,
                        isWareOrder = o.Is_WareOrder,
                        copies = o.copies,
                        mode = "消费扣款",
                        modeValue = mode,
                        dataType = 0,
                        // 消费扣款模式：订餐时不扣款，取餐时才扣，故统一为已订餐（待取餐）
                        status = "已订餐",
                        consumeTime = (DateTime?)null,
                        dishes = dishes
                    });
                }
            }

            // 时间区间已在数据库查询中按下单时间过滤，此处不再做内存过滤
            return Ok(list);
        }

        /// <summary>订餐模式：ST_SysParam.Param_Code='DC.Solution'，1=订餐扣款，0=消费扣款</summary>
        private string OrderMode()
        {
            string mode = db.ST_SysParam.Where(s => s.Param_Code == "DC.Solution")
                .Select(s => s.Param_Value).FirstOrDefault();
            return (mode ?? "0").Trim() == "1" ? "1" : "0";
        }

        /// <summary>
        /// 当前订餐模式（供前端订餐页判断）：
        ///   mode='1' 订餐扣款 —— 下单即从一卡通余额扣款；
        ///   mode='0' 消费扣款 —— 订餐不扣款，取餐时才扣。
        /// 前端不得自行假设扣款时机，一律以此接口返回为准。
        /// </summary>
        [HttpGet, Route("canteen/ordermode")]
        public IHttpActionResult OrderModeInfo()
        {
            string mode = OrderMode();
            bool payAtOrder = mode == "1";
            return Ok(new
            {
                mode,
                modeText = payAtOrder ? "订餐扣款" : "消费扣款",
                // 是否下单即扣款
                payAtOrder,
                // 取餐时才扣款
                payAtPickup = !payAtOrder,
                tip = payAtOrder
                    ? "订餐扣款：提交订单即从一卡通余额扣款，退订将原路退回余额。"
                    : "消费扣款：提交订单不扣款，取餐时才从一卡通余额扣款。"
            });
        }

        // ================= 客服信息（ST_SysParam） =================
        /// <summary>
        /// 客服信息：客服电话 / 服务窗口 / 服务时间。
        /// 取值来自 ST_SysParam：SYS.ServicePhone / SYS.ServiceWindow / SYS.ServiceTime，
        /// 后台未配置时返回空串（前端展示「未配置」），不在代码里写死演示值。
        /// 允许匿名：尚未绑定成功的用户同样需要看到客服电话求助。
        /// </summary>
        [HttpGet, AllowAnonymous, Route("service/info")]
        public IHttpActionResult ServiceInfo()
        {
            string phone = SysParamValue("SYS.ServicePhone");
            return Ok(new
            {
                servicePhone = phone,
                // 拨号用号码：去掉空格/短横线等非数字字符（保留开头的 +）
                servicePhoneTel = TelOf(phone),
                serviceWindow = SysParamValue("SYS.ServiceWindow"),
                serviceTime = SysParamValue("SYS.ServiceTime")
            });
        }

        /// <summary>读取系统参数（ST_SysParam.Param_Code），未配置返回空串</summary>
        private string SysParamValue(string code)
        {
            string v = db.ST_SysParam.Where(s => s.Param_Code == code)
                .Select(s => s.Param_Value).FirstOrDefault();
            return v == null ? "" : v.Trim();
        }

        /// <summary>客服电话转可拨号号码：保留数字与开头的 +</summary>
        private static string TelOf(string phone)
        {
            if (string.IsNullOrEmpty(phone)) return "";
            var sb = new System.Text.StringBuilder();
            foreach (char c in phone)
            {
                if (char.IsDigit(c) || (c == '+' && sb.Length == 0)) sb.Append(c);
            }
            return sb.ToString();
        }

        private static string RepastName(string repastNo, Dictionary<string, string> repasts)
        {
            string name;
            if (repastNo != null && repasts.TryGetValue(repastNo, out name)) return name;
            return repastNo;
        }

        private static object Dish(int wareId, decimal price, int copies, Dictionary<int, string> wareNames)
        {
            string name;
            if (!wareNames.TryGetValue(wareId, out name)) name = "";
            return new
            {
                wareId = wareId,
                wareName = name,
                warePrice = price,
                copies = copies,
                subtotal = price * copies
            };
        }

        /// <summary>
        /// 退订：DC.Solution=1 订餐扣款 → 退 DC_OrderData 并原路退回余额（写 XF_Consume 退款流水）；
        /// =0 消费扣款 → 订餐时未扣款，直接删除 SF_OrderData 记录。
        /// </summary>
        [HttpPost, Route("canteen/cancel")]
        public IHttpActionResult CancelOrder([FromBody] CancelOrderReq req)
        {
            if (req == null || string.IsNullOrEmpty(req.orderNo)) return Ok(new { success = false, msg = "订单号不能为空" });
            string mode = OrderMode();
            if (mode != "1")
            {
                var sf = db.SF_OrderData.FirstOrDefault(x => x.Person_ID == Pid && x.Order_No == req.orderNo);
                if (sf == null) return Ok(new { success = false, msg = "订单不存在" });

                // 撤销同样受 DC_Repast 截止时间约束：过了截止时间（已备餐）不允许撤销
                DateTime sfDate;
                if (DateTime.TryParse(sf.Order_date, out sfDate))
                {
                    string sfTip;
                    if (!CheckRepastCancellable(sf.Repast_No, sfDate.Date, out sfTip))
                        return Ok(new { success = false, msg = sfTip });
                }

                var sfOrderSubs = db.SF_OrderDataSub.Where(s => s.Order_No == sf.Order_No).ToList();
                foreach (var s in sfOrderSubs) db.SF_OrderDataSub.Remove(s);

                db.SF_OrderData.Remove(sf);
                db.SaveChanges();
                // 消费扣款模式订餐时未扣钱，退订只取消订单、没有任何退款发生
                return Ok(new { success = true, refunded = 0, refundAmount = 0, mode = mode, modeText = "消费扣款" });
            }

            var o = db.DC_OrderData.FirstOrDefault(x => x.Person_ID == Pid && x.Order_No == req.orderNo);
            if (o == null) return Ok(new { success = false, msg = "订单不存在" });
            if (o.Data_Type == 1 || o.Consume_Time.HasValue) return Ok(new { success = false, msg = "已取餐，无法取消" });

            // 撤销同样受 DC_Repast 截止时间约束：过了截止时间（已备餐）不允许撤销
            DateTime dcDate;
            if (DateTime.TryParse(o.Order_Date, out dcDate))
            {
                string dcTip;
                if (!CheckRepastCancellable(o.Repast_No, dcDate.Date, out dcTip))
                    return Ok(new { success = false, msg = dcTip });
            }

            var card = db.ST_Card.FirstOrDefault(x => x.Person_ID == Pid);
            decimal refunded = 0;
            if (card != null && o.Order_Fund.HasValue)
            {
                decimal before = card.Card_Balance;
                card.Card_Balance = before + o.Order_Fund.Value;
                refunded = o.Order_Fund.Value;
                db.XF_Consume.Add(new XF_Consume
                {
                    Person_ID = Pid, System_No = "", Consume_Mode = 21, Consume_Time = DateTime.Now,
                    Consume_Fund = -o.Order_Fund.Value, Before_Fund = before, Repast_No = o.Repast_No,
                    MOC_No = "WXH5", Card_Balance = card.Card_Balance, Data_Type = 1,
                    Remark = "微信取消订餐退款", OrderID = o.Order_No
                });
            }
            var orderSubs = db.DC_OrderDataSub.Where(s => s.Order_No == o.Order_No).ToList();
            foreach (var s in orderSubs) db.DC_OrderDataSub.Remove(s);
            db.DC_OrderData.Remove(o);
            db.SaveChanges();
            return Ok(new { success = true, refunded = refunded > 0, refundAmount = refunded, mode = mode, modeText = "订餐扣款" });
        }

        private DateTime ParseDate(string s, DateTime def)
        {
            DateTime d;
            return DateTime.TryParse(s, out d) ? d : def;
        }

        /// <summary>解析区间起止日（yyyy-MM-dd）为当天 00:00:00；空或非法返回 null（表示不限）</summary>
        private static DateTime? ParseDay(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            DateTime d;
            if (!DateTime.TryParse(s, out d)) return null;
            return d.Date;
        }

        // ================= 订餐规则（DC_Repast）：Can_Order / Order_Days / End_Time =================
        // 规则说明：
        //   DC_Repast 通过 Repast_No 与 SF_Repast 关联。Can_Order=1 允许订餐，=0 不允许订餐。
        //   Order_Days 为需提前预定的天数，End_Time 为截止时间；
        //   例：Order_Days=1、End_Time=12:00 → 用餐日 D 的订餐截止时间为 (D-1) 日 12:00，即需在前一天 12 点前预定。
        //   因此「最晚可订用餐日」= 今天 + Order_Days；若今天已过今天的 End_Time，则再顺延 1 天。
        //   未在 DC_Repast 配置的餐别（hasRule=false）按旧规则处理：允许订餐、不限截止时间。

        /// <summary>餐别订餐规则（由 DC_Repast 解析而来）</summary>
        private class RepastRule
        {
            public bool CanOrder = true;
            public int OrderDays;
            public string EndTime = "";
            public DateTime? LatestOrderDate;   // 最晚可订的用餐日期（含当天）；null 表示已无可订日期
            public DateTime? LatestDeadline;    // 该最晚日期对应的订餐截止时刻
            public string DeadlineTip = "";
        }

        /// <summary>把 "12:00" / "12:00:00" 解析为 TimeSpan；空或非法按 00:00 处理</summary>
        private static TimeSpan ParseHhMm(string s)
        {
            if (string.IsNullOrEmpty(s)) return TimeSpan.Zero;
            TimeSpan ts;
            if (TimeSpan.TryParse(s.Trim(), out ts)) return ts;
            DateTime d;
            if (DateTime.TryParse(s.Trim(), out d)) return d.TimeOfDay;
            return TimeSpan.Zero;
        }

        /// <summary>日期对应的星期序号：周一=1 .. 周日=7（与 XF_WareInWeek.Ware_Week 一致）</summary>
        private static int WeekOf(DateTime date)
        {
            return ((int)date.DayOfWeek + 6) % 7 + 1;
        }

        /// <summary>用餐日 D 的订餐截止时刻 = (D - Order_Days) 日的 End_Time</summary>
        private static DateTime DeadlineOf(DateTime orderDate, int orderDays, string endTime)
        {
            return orderDate.Date.AddDays(-orderDays).Add(ParseHhMm(endTime));
        }

        /// <summary>根据 DC_Repast 记录与当前时间，解析出该餐别的订餐规则与最晚可订日期</summary>
        private static RepastRule BuildRepastRule(DC_Repast dc, DateTime now)
        {
            var r = new RepastRule();
            if (dc == null) return r;   // 未配置规则 → 默认可订、不限份数/截止时间

            r.CanOrder = dc.Can_Order;
            r.OrderDays = dc.Order_Days;
            r.EndTime = dc.End_Time ?? "";

            DateTime today = now.Date;
            DateTime todayDeadline = today.Add(ParseHhMm(r.EndTime));
            // 今天尚未到今天的截止时间 → 可订到 今天+Order_Days；否则顺延一天
            int add = dc.Order_Days + (now > todayDeadline ? 1 : 0);
            r.LatestOrderDate = today.AddDays(add);
            r.LatestDeadline = r.LatestOrderDate.Value.AddDays(-dc.Order_Days).Add(ParseHhMm(r.EndTime));

            if (dc.Order_Days > 0)
                r.DeadlineTip = string.Format("需提前 {0} 天预定，{1:MM-dd HH:mm} 前截止，最晚可订 {2:yyyy-MM-dd}",
                    dc.Order_Days, r.LatestDeadline.Value, r.LatestOrderDate.Value);
            else
                r.DeadlineTip = string.Format("当天 {0:hh\\:mm} 前截止，最晚可订 {1:yyyy-MM-dd}",
                    ParseHhMm(r.EndTime), r.LatestOrderDate.Value);
            //DateTime HH（24 小时制）、hh（12 小时制）	: 直接写
            //TimeSpan    hh（没有 HH）	自定义格式里必须转义为 \:
            return r;
        }

        /// <summary>
        /// 校验某餐别在某用餐日是否仍可订（仅看订餐规则，不含份数）：
        /// Can_Order=0 直接拒绝；已过 Order_Days/End_Time 截止时间也拒绝。
        /// </summary>
        private static bool CheckRepastCanOrder(DC_Repast dc, DateTime orderDate, DateTime now, out string tip)
        {
            tip = "";
            if (dc == null) return true;              // 未配置规则 → 不拦截
            if (!dc.Can_Order)
            {
                tip = "该餐别未开放订餐";
                return false;
            }
            DateTime deadline = DeadlineOf(orderDate, dc.Order_Days, dc.End_Time);
            if (now > deadline)
            {
                tip = string.Format("已过订餐截止时间（{0:MM-dd HH:mm}），无法预订 {1:yyyy-MM-dd} 的餐",
                    deadline, orderDate);
                return false;
            }
            tip = string.Format("需提前 {0} 天预定，{1:MM-dd HH:mm} 前截止", dc.Order_Days, deadline);
            return true;
        }

        /// <summary>
        /// 撤销订餐校验：同样受 DC_Repast 截止时间约束（过了截止时间说明后厨已备餐，不允许撤销）。
        /// </summary>
        private bool CheckRepastCancellable(string repastNo, DateTime orderDate, out string tip)
        {
            tip = "";
            var dc = db.DC_Repast.FirstOrDefault(x => x.Repast_No == repastNo);
            if (dc == null) return true;
            DateTime deadline = DeadlineOf(orderDate, dc.Order_Days, dc.End_Time);
            if (DateTime.Now > deadline)
            {
                tip = string.Format("已过订餐截止时间（{0:MM-dd HH:mm}），无法取消", deadline);
                return false;
            }
            return true;
        }

        /// <summary>
        /// 已预定份数：按 Ware_ID 汇总「今天及以后用餐」的订单份数，并只保留与 week（周几）匹配的记录。
        /// DC.Solution=1 取 DC_OrderDataSub + DC_OrderData；=0 取 SF_OrderDataSub + SF_OrderData。
        /// 退订/撤销为物理删除，故删除后份数自动释放，无需另记负数。
        /// </summary>
        private Dictionary<int, int> OrderedCopies(string repastNo, int week)
        {
            var res = new Dictionary<int, int>();
            if (string.IsNullOrEmpty(repastNo)) return res;
            string today = DateTime.Now.ToString("yyyy-MM-dd");

            List<WareCopiesRow> rows;
            if (OrderMode() == "1")
            {
                rows = db.Database.SqlQuery<WareCopiesRow>(@"
                    SELECT s.Ware_ID AS Ware_ID, ISNULL(m.Order_Date,'') AS Order_Date, SUM(s.Ware_Copies) AS Copies
                    FROM DC_OrderDataSub s
                    JOIN DC_OrderData m ON m.Order_No = s.Order_No
                    WHERE ISNULL(m.Repast_No,'') = @repastNo AND m.Order_Date >= @today
                    GROUP BY s.Ware_ID, ISNULL(m.Order_Date,'')",
                    new SqlParameter("@repastNo", repastNo),
                    new SqlParameter("@today", today)).ToList();
            }
            else
            {
                rows = db.Database.SqlQuery<WareCopiesRow>(@"
                    SELECT s.Ware_ID AS Ware_ID, ISNULL(m.Order_date,'') AS Order_Date, SUM(s.Ware_Copies) AS Copies
                    FROM SF_OrderDataSub s
                    JOIN SF_OrderData m ON m.Order_No = s.Order_No
                    WHERE ISNULL(m.Repast_No,'') = @repastNo AND m.Order_date >= @today
                    GROUP BY s.Ware_ID, ISNULL(m.Order_date,'')",
                    new SqlParameter("@repastNo", repastNo),
                    new SqlParameter("@today", today)).ToList();
            }

            foreach (var r in rows)
            {
                DateTime d;
                if (!DateTime.TryParse(r.Order_Date, out d)) continue;      // 用餐日期不可解析的不参与扣减
                if (WeekOf(d) != week) continue;                          // 菜谱按周几匹配，只扣同周几的预定
                int cur;
                res.TryGetValue(r.Ware_ID, out cur);
                res[r.Ware_ID] = cur + r.Copies.GetValueOrDefault();
            }
            return res;
        }

        /// <summary>
        /// 取菜谱行 XF_WareInWeek.Order_Copies 作为该菜品在该餐别/周几下的可订总量。
        /// 未配置（返回 false）表示不限量；areaNo 为空时不按食堂过滤。
        /// </summary>
        private bool TryGetWareLimit(int wareId, string repastNo, int week, string areaNo, out int limit)
        {
            string sql = @"
                SELECT ISNULL(w.Order_Copies, 0) AS Order_Copies
                FROM XF_WareInWeek w
                WHERE w.Ware_ID = @wareId AND w.Ware_Week = @week AND ISNULL(w.Repast_No,'') = @repastNo
                  AND (@areaNo = '' OR ISNULL(w.Area_No,'') = @areaNo)";
            var rows = db.Database.SqlQuery<WareCopiesRow>(sql,
                new SqlParameter("@wareId", wareId),
                new SqlParameter("@week", week),
                new SqlParameter("@repastNo", repastNo ?? ""),
                new SqlParameter("@areaNo", areaNo ?? "")).ToList();

            if (rows.Count == 0)
            {
                limit = 0;
                return false;      // 菜谱未配置该菜品 → 不做份数限制（保持原有宽松行为）
            }
            // 多行（多食堂）时取总量最大值，避免因任一食堂行缺值而误判为 0
            int max = rows.Where(x => x.Order_Copies.HasValue).Select(x => x.Order_Copies.Value).DefaultIfEmpty(0).Max();
            bool hasValue = rows.Any(x => x.Order_Copies.HasValue);
            limit = max;
            return hasValue;
        }
    }

    /// <summary>SqlQuery 载体：Ware_ID + 用餐日期 + 份数</summary>
    public class WareCopiesRow
    {
        public int Ware_ID { get; set; }
        public string Order_Date { get; set; }
        public int? Copies { get; set; }
        public int? Order_Copies { get; set; }
    }

    public class TodayMenuRow
    {
        public int Ware_ID { get; set; }
        public string Ware_Name { get; set; }
        public decimal Ware_Price { get; set; }
        public string Ware_Unit { get; set; }
        public string Type_Name { get; set; }
        public string Remark { get; set; }
        public int? Order_Copies { get; set; }
    }
    public class MenuRow
    {
        public int Ware_ID { get; set; }
        public string Ware_Name { get; set; }
        public decimal Ware_Price { get; set; }
        public string Ware_Unit { get; set; }
        public string Type_Name { get; set; }
        public string Remark { get; set; }
        public int? Order_Copies { get; set; }
        public bool HasPhoto { get; set; }
    }
    public class LeaveSubmitReq { public string kindNo { get; set; } public string timeBgn { get; set; } public string timeEnd { get; set; } public string remark { get; set; } public string scene { get; set; } }
    public class FaceUploadReq { public string photo { get; set; } }
    public class OrderItemReq { public int wareId { get; set; } public int copies { get; set; } public decimal price { get; set; } }
    public class OrderReq { public string repastNo { get; set; } public string areaNo { get; set; } public string orderDate { get; set; } public List<OrderItemReq> items { get; set; } }
    public class CancelOrderReq { public string orderNo { get; set; } }
}
