using System;
using System.Net;
using System.Web;
using System.Web.Http;
using PsnMgr.Bs;
using PsnMgrService.Services.Attendance;

namespace PsnMgr.Controllers.Attendance
{
    /// <summary>
    /// 考勤管理-统计报表 RESTful 接口（18 个规定接口 + 辅助导出/快照/下载），.NET Framework Web API 2 版。
    /// 与 NetCore AttendanceReportController 一一对应，业务全部委托 Services/Attendance 共享层。
    /// </summary>
    [RoutePrefix("api/attendance/reports")]
    public class BsAttendanceReportController : ApiController
    {
        private string CurrentUser { get { return BsIdentity.CurrentUserNo() ?? string.Empty; } }

        private string KqAccount
        {
            get
            {
                System.Collections.Generic.IEnumerable<string> values;
                if (Request != null && Request.Headers != null && Request.Headers.TryGetValues("X-KQ-Account", out values))
                    return string.Join(",", values).Trim();
                return string.Empty;
            }
        }

        private IHttpActionResult Envelope(AttResult result)
        {
            if (result.FileBytes != null)
                return new BsBinaryFileResult(result.FileBytes, result.FileName, result.ContentType);
            return new BsJsonResult((HttpStatusCode)result.Status, new BsEnvelope
            {
                Code = result.Code,
                Message = result.Message,
                Data = result.Data,
                Warning = result.Warning,
            });
        }

        private KqFilterRequest QueryFilter()
        {
            var uri = Request != null && Request.RequestUri != null ? Request.RequestUri : null;
            var nvc = uri != null ? HttpUtility.ParseQueryString(uri.Query) : null;
            return KqFilterBinder.Bind(k => nvc != null ? nvc[k] : null);
        }

        private bool AccountsExplicitInQuery
        {
            get
            {
                var uri = Request != null && Request.RequestUri != null ? Request.RequestUri : null;
                var nvc = uri != null ? HttpUtility.ParseQueryString(uri.Query) : null;
                if (nvc == null) return false;
                foreach (string key in nvc.AllKeys)
                    if (string.Equals(key, "accounts", StringComparison.OrdinalIgnoreCase) || string.Equals(key, "accountCodes", StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
        }

        private KqFilterRequest BodyOrQuery(KqFilterRequest body)
        {
            if (body == null) return QueryFilter();
            var q = QueryFilter();
            if (string.IsNullOrWhiteSpace(body.DateBgn)) body.DateBgn = q.DateBgn;
            if (string.IsNullOrWhiteSpace(body.DateEnd)) body.DateEnd = q.DateEnd;
            if (string.IsNullOrWhiteSpace(body.Month)) body.Month = q.Month;
            if (body.DeptId == null) body.DeptId = q.DeptId;
            if (body.DeptIds == null || body.DeptIds.Count == 0) body.DeptIds = q.DeptIds;
            if (body.PersonId == null) body.PersonId = q.PersonId;
            if (body.PersonIds == null || body.PersonIds.Count == 0) body.PersonIds = q.PersonIds;
            if (body.Accounts == null) body.Accounts = q.Accounts;
            if (body.Columns == null || body.Columns.Count == 0) body.Columns = q.Columns;
            if (string.IsNullOrWhiteSpace(body.Keyword)) body.Keyword = q.Keyword;
            if (string.IsNullOrWhiteSpace(body.ClassNo)) body.ClassNo = q.ClassNo;
            if (string.IsNullOrWhiteSpace(body.ExceptionType)) body.ExceptionType = q.ExceptionType;
            if (string.IsNullOrWhiteSpace(body.ExportMode)) body.ExportMode = q.ExportMode;
            return body;
        }

        /* ==================== 日报表（4 个） ==================== */

        [HttpGet]
        [Route("daily")]
        [BsRequire("attendance:report:daily")]
        public IHttpActionResult Daily(int page = 1, int pageSize = 50)
            => Envelope(KqReportDaily.List(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

        [HttpGet]
        [Route("daily/person-day")]
        [BsRequire("attendance:report:daily")]
        public IHttpActionResult DailyPersonDay(int personId, string date)
            => Envelope(KqReportDaily.PersonDay(KqAccount, CurrentUser, personId, date));

        [HttpPost]
        [Route("daily/export")]
        [BsRequire("attendance:report:export")]
        public IHttpActionResult DailyExport(KqFilterRequest body)
            => Envelope(KqReportExport.Export(KqAccount, CurrentUser, "KqDaily", BodyOrQuery(body), false));

        [HttpPost]
        [Route("daily/snapshot")]
        [BsRequire("attendance:report:snapshot")]
        public IHttpActionResult DailySnapshot(KqFilterRequest body)
            => Envelope(KqReportExport.SnapshotCreate(KqAccount, CurrentUser, "KqDaily", BodyOrQuery(body), false));

        /* ==================== 月报表（6 个 + 导出/快照辅助） ==================== */

        [HttpGet]
        [Route("monthly")]
        [BsRequire("attendance:report:month")]
        public IHttpActionResult Monthly(int page = 1, int pageSize = 50)
            => Envelope(KqReportMonthly.List(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

        [HttpGet]
        [Route("monthly/adjust-logs")]
        [BsRequire("attendance:report:month")]
        public IHttpActionResult MonthlyAdjustLogs(int? personId = null, int? action = null, string dateBgn = null, string dateEnd = null, int page = 1, int pageSize = 50)
            => Envelope(KqReportMonthly.AdjustLogs(KqAccount, CurrentUser, personId, action, dateBgn, dateEnd, page, pageSize));

        [HttpPost]
        [Route("monthly/calc/preview")]
        [BsRequire("attendance:report:month:calc")]
        public IHttpActionResult MonthlyCalcPreview(KqMonthlyCalcRequest req) => Envelope(KqReportMonthly.CalcPreview(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("monthly/calc")]
        [BsRequire("attendance:report:month:calc")]
        public IHttpActionResult MonthlyCalc(KqMonthlyCalcRequest req) => Envelope(KqReportMonthly.CreateCalc(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("monthly/adjust")]
        [BsRequire("attendance:report:month:adjust")]
        public IHttpActionResult MonthlyAdjust(KqMonthlyAdjustRequest req) => Envelope(KqReportMonthly.Adjust(KqAccount, CurrentUser, req));

        [HttpGet]
        [Route("monthly/{personId}")]
        [BsRequire("attendance:report:month")]
        public IHttpActionResult MonthlyDetail(int personId) => Envelope(KqReportMonthly.Detail(KqAccount, CurrentUser, personId));

        [HttpPost]
        [Route("monthly/export")]
        [BsRequire("attendance:report:export")]
        public IHttpActionResult MonthlyExport(KqFilterRequest body)
            => Envelope(KqReportExport.Export(KqAccount, CurrentUser, "KqMonthly", BodyOrQuery(body), false));

        [HttpPost]
        [Route("monthly/snapshot")]
        [BsRequire("attendance:report:snapshot")]
        public IHttpActionResult MonthlySnapshot(KqFilterRequest body)
            => Envelope(KqReportExport.SnapshotCreate(KqAccount, CurrentUser, "KqMonthly", BodyOrQuery(body), false));

        /* ==================== 年报表（5 个 + 快照辅助） ==================== */

        [HttpGet]
        [Route("yearly")]
        [BsRequire("attendance:report:year")]
        public IHttpActionResult Yearly(int page = 1, int pageSize = 50)
            => Envelope(KqReportYearly.List(KqAccount, CurrentUser, QueryFilter(), AccountsExplicitInQuery, page, pageSize));

        [HttpGet]
        [Route("yearly/accounts")]
        [BsRequire("attendance:report:year")]
        public IHttpActionResult YearlyAccounts() => Envelope(KqReportYearly.Accounts(KqAccount, CurrentUser));

        [HttpPost]
        [Route("yearly/total/preview")]
        [BsRequire("attendance:report:year:total")]
        public IHttpActionResult YearlyTotalPreview(KqYearTotalRequest req) => Envelope(KqReportYearly.TotalPreview(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("yearly/total")]
        [BsRequire("attendance:report:year:total")]
        public IHttpActionResult YearlyTotal(KqYearTotalRequest req) => Envelope(KqReportYearly.TotalCreate(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("yearly/export")]
        [BsRequire("attendance:report:export")]
        public IHttpActionResult YearlyExport(KqFilterRequest body)
            => Envelope(KqReportExport.Export(KqAccount, CurrentUser, "KqYearly", BodyOrQuery(body), body?.Accounts != null || AccountsExplicitInQuery));

        [HttpPost]
        [Route("yearly/snapshot")]
        [BsRequire("attendance:report:snapshot")]
        public IHttpActionResult YearlySnapshot(KqFilterRequest body)
            => Envelope(KqReportExport.SnapshotCreate(KqAccount, CurrentUser, "KqYearly", BodyOrQuery(body), body?.Accounts != null || AccountsExplicitInQuery));

        /* ==================== 通用：快照与作业（3 个 + 下载辅助） ==================== */

        [HttpGet]
        [Route("snapshots")]
        [BsRequire("attendance:report:daily", "attendance:report:month", "attendance:report:year", "attendance:report:snapshot")]
        public IHttpActionResult Snapshots(string reportType = null, int page = 1, int pageSize = 50)
            => Envelope(KqReportExport.Snapshots(KqAccount, reportType, page, pageSize));

        [HttpGet]
        [Route("snapshots/{snapshotId}/download")]
        [BsRequire("attendance:report:daily", "attendance:report:month", "attendance:report:year", "attendance:report:snapshot")]
        public IHttpActionResult SnapshotDownload(long snapshotId) => Envelope(KqReportExport.SnapshotDownload(snapshotId));

        [HttpGet]
        [Route("jobs/{jobId}")]
        [BsRequire("attendance:report:daily", "attendance:report:month", "attendance:report:year", "attendance:report:export", "attendance:report:month:calc", "attendance:report:year:total")]
        public IHttpActionResult Job(string jobId) => Envelope(KqJobs.GetJob(jobId, CurrentUser));

        [HttpPost]
        [Route("jobs/{jobId}/cancel")]
        [BsRequire("attendance:report:export", "attendance:report:month:calc", "attendance:report:year:total", "attendance:report:daily", "attendance:report:month", "attendance:report:year")]
        public IHttpActionResult CancelJob(string jobId) => Envelope(KqJobs.CancelJob(jobId, CurrentUser));

        [HttpGet]
        [Route("jobs/{jobId}/download")]
        [BsRequire("attendance:report:daily", "attendance:report:month", "attendance:report:year", "attendance:report:export")]
        public IHttpActionResult JobDownload(string jobId) => Envelope(KqJobs.Download(jobId));
    }
}
