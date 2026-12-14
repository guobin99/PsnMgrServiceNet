using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Card
{
    /// <summary>
    /// 卡务中心-结算与报表（第五章至第八章，菜单 910401–910405）。
    ///
    /// 五个报表共用一套契约：列定义 + 数据行 + 合计 + 分页（3.4）。
    /// 报表全部只读；唯一写入是导出任务（BS_ReportJob），不触碰 CS 业务表。
    /// 除文档 10.1 的 15 个接口外，另有两个页面必需的只读接口：
    ///   GET roster/{personId}/qrcode —— 花名册二维码缩略图（需鉴权，不能直接给 img src）；
    ///   GET jobs/{jobNo}/download    —— 异步导出文件流下载。
    /// 与 NetCore 版 CardReportsController 同名同签名、同错误码。
    /// </summary>
    [RoutePrefix("api/card/reports")]
    public class BsReportsController : ApiController
    {
        private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

        private static string CurrentUser
        {
            get { return BsIdentity.CurrentUserNo() ?? string.Empty; }
        }

        /* ================= 一、会计出纳报表（4.4） ================= */

        /// <summary>GET api/card/reports/cashier：收支汇总 + 押金卡费两段数据。</summary>
        [HttpGet]
        [Route("cashier")]
        [BsRequire("card:report:cashier:view")]
        public IHttpActionResult Cashier([FromUri] ReportQuery query)
        {
            using (var db = SqlAccess.Open())
            {
                IHttpActionResult error;
                var scope = Prepare(db, query, "card.report.cashier", out error);
                if (error != null) return error;

                try
                {
                    var result = CardReportBiz.Cashier(db, scope, query);
                    var body = result.Income.ToBody();
                    body["from"] = result.From;
                    body["to"] = result.To;
                    body["cashierNo"] = result.CashierNo;
                    body["cashierName"] = result.CashierName;
                    body["subsidyAsCash"] = result.SubsidyAsCash;
                    body["cards"] = result.Cards;
                    body["foregift"] = result.Foregift.ToBody();

                    BsAudit.Log("card-report", "query", "card.report.cashier", null,
                        new { query.From, query.To, query.CashierNo, query.DeptNos, query.IncludeDeleted, query.SubsidyAsCash },
                        new { rows = result.Income.Rows.Count });
                    return BsApi.Ok(body);
                }
                catch (Exception ex)
                {
                    return ReportError(ex);
                }
            }
        }

        /// <summary>GET api/card/reports/cashier/voucher-text：凭证摘要文本（不落库）。</summary>
        [HttpGet]
        [Route("cashier/voucher-text")]
        [BsRequire("card:report:cashier:view")]
        public IHttpActionResult CashierVoucher([FromUri] ReportQuery query)
        {
            using (var db = SqlAccess.Open())
            {
                IHttpActionResult error;
                var scope = Prepare(db, query, "card.report.cashier", out error);
                if (error != null) return error;

                try
                {
                    decimal netCash;
                    string from;
                    string to;
                    var text = CardReportBiz.VoucherText(db, scope, query, out netCash, out from, out to);
                    BsAudit.Log("card-report", "voucher-text", "card.report.cashier", null,
                        new { query.From, query.To, query.CashierNo }, new { netCash });
                    return BsApi.Ok(new { text, netCash, from, to });
                }
                catch (Exception ex)
                {
                    return ReportError(ex);
                }
            }
        }

        /// <summary>GET api/card/reports/cashier/export：导出 xlsx，超过阈值转异步。</summary>
        [HttpGet]
        [Route("cashier/export")]
        [BsRequire("card:report:cashier:export")]
        public IHttpActionResult CashierExport([FromUri] ReportQuery query)
        {
            return Export("card.report.cashier", null, query);
        }

        /* ================= 二、账户余额表（5.5） ================= */

        /// <summary>GET api/card/reports/balance/summary：部门汇总（人数、余额、占比）。</summary>
        [HttpGet]
        [Route("balance/summary")]
        [BsRequire("card:report:balance:view")]
        public IHttpActionResult BalanceSummary([FromUri] ReportQuery query)
        {
            using (var db = SqlAccess.Open())
            {
                if (string.IsNullOrWhiteSpace(query.AsOf)) query.AsOf = ReportUtil.DateText(DateTime.Today);
                IHttpActionResult error;
                var scope = Prepare(db, query, "card.report.balance", out error);
                if (error != null) return error;

                try
                {
                    var payload = CardReportBiz.BalanceSummary(db, scope, query);
                    if (!scope.HasPermission)
                    {
                        BsAudit.Log("card-report", "query-empty", "card.report.balance", null,
                            new { query.AsOf }, new { reason = "no-dept-right" });
                        return BsApi.Fail(HttpStatusCode.Conflict, "40904", "未配置部门权限，请联系管理员");
                    }

                    var body = payload.ToBody();
                    body["asOf"] = payload.AsOf;
                    BsAudit.Log("card-report", "query", "card.report.balance", "summary",
                        new { query.AsOf, query.DeptNos, query.IncludeDeleted },
                        new { rows = payload.Rows.Count, basis = payload.Basis });
                    return BsApi.Ok(body);
                }
                catch (Exception ex)
                {
                    return ReportError(ex);
                }
            }
        }

        /// <summary>GET api/card/reports/balance/detail：人员明细（分页）。</summary>
        [HttpGet]
        [Route("balance/detail")]
        [BsRequire("card:report:balance:view")]
        public IHttpActionResult BalanceDetail([FromUri] ReportQuery query)
        {
            using (var db = SqlAccess.Open())
            {
                if (string.IsNullOrWhiteSpace(query.AsOf)) query.AsOf = ReportUtil.DateText(DateTime.Today);
                query.Page = query.Page <= 0 ? 1 : query.Page;
                query.PageSize = query.PageSize <= 0 ? 50 : Math.Min(query.PageSize, 200);
                IHttpActionResult error;
                var scope = Prepare(db, query, "card.report.balance", out error);
                if (error != null) return error;

                try
                {
                    var payload = CardReportBiz.BalanceDetail(db, scope, query);
                    if (!scope.HasPermission)
                        return BsApi.Fail(HttpStatusCode.Conflict, "40904", "未配置部门权限，请联系管理员");

                    var body = payload.ToBody();
                    body["asOf"] = payload.AsOf;
                    BsAudit.Log("card-report", "query", "card.report.balance", "detail",
                        new { query.AsOf, query.DeptNos, query.Keyword, query.Page, query.PageSize },
                        new { rows = payload.Rows.Count, total = payload.Total });
                    return BsApi.Ok(body);
                }
                catch (Exception ex)
                {
                    return ReportError(ex);
                }
            }
        }

        /// <summary>GET api/card/reports/balance/export：导出当前视图。</summary>
        [HttpGet]
        [Route("balance/export")]
        [BsRequire("card:report:balance:export")]
        public IHttpActionResult BalanceExport([FromUri] ReportQuery query)
        {
            if (string.IsNullOrWhiteSpace(query.AsOf)) query.AsOf = ReportUtil.DateText(DateTime.Today);
            var viewMode = ReportScope.SplitList(query.ViewColumns)
                .Any(item => item.Equals("view:detail", StringComparison.OrdinalIgnoreCase))
                ? "detail"
                : "summary";
            return Export("card.report.balance", viewMode, query);
        }

        /* ================= 三、卡状态统计表（6.4） ================= */

        /// <summary>GET api/card/reports/card-state：按部门/卡类的状态统计。</summary>
        [HttpGet]
        [Route("card-state")]
        [BsRequire("card:report:cardState:view")]
        public IHttpActionResult CardState([FromUri] ReportQuery query)
        {
            using (var db = SqlAccess.Open())
            {
                IHttpActionResult error;
                var scope = Prepare(db, query, "card.report.cardState", out error);
                if (error != null) return error;

                try
                {
                    if (string.IsNullOrWhiteSpace(query.From))
                        query.From = ReportUtil.DateText(new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1));
                    if (string.IsNullOrWhiteSpace(query.To)) query.To = ReportUtil.DateText(DateTime.Today);

                    var payload = CardReportBiz.CardState(db, scope, query);
                    BsAudit.Log("card-report", "query", "card.report.cardState", null,
                        new { query.From, query.To, query.DeptNos, query.TypeNos, query.Mode, query.Compare },
                        new { rows = payload.Rows.Count });
                    return BsApi.Ok(payload.ToBody());
                }
                catch (Exception ex)
                {
                    return ReportError(ex);
                }
            }
        }

        /// <summary>GET api/card/reports/card-state/trend：近 12 期趋势。</summary>
        [HttpGet]
        [Route("card-state/trend")]
        [BsRequire("card:report:cardState:view")]
        public IHttpActionResult CardStateTrend([FromUri] ReportQuery query)
        {
            using (var db = SqlAccess.Open())
            {
                IHttpActionResult error;
                var scope = Prepare(db, query, "card.report.cardState", out error);
                if (error != null) return error;

                try
                {
                    var payload = CardReportBiz.CardStateTrend(db, scope, query);
                    return BsApi.Ok(payload);
                }
                catch (Exception ex)
                {
                    return ReportError(ex);
                }
            }
        }

        /// <summary>GET api/card/reports/card-state/export：导出。</summary>
        [HttpGet]
        [Route("card-state/export")]
        [BsRequire("card:report:cardState:export")]
        public IHttpActionResult CardStateExport([FromUri] ReportQuery query)
        {
            return Export("card.report.cardState", null, query);
        }

        /* ================= 四、资金明细报表（7.5） ================= */

        /// <summary>GET api/card/reports/fund-detail：明细分页查询。</summary>
        [HttpGet]
        [Route("fund-detail")]
        [BsRequire("card:report:fundDetail:view")]
        public IHttpActionResult FundDetail([FromUri] ReportQuery query)
        {
            using (var db = SqlAccess.Open())
            {
                query.Page = query.Page <= 0 ? 1 : Math.Min(query.Page, 200);
                query.PageSize = query.PageSize <= 0 ? 50 : Math.Min(query.PageSize, 200);
                IHttpActionResult error;
                var scope = PrepareRange(db, query, out error);
                if (error != null) return error;

                try
                {
                    var payload = CardReportBiz.FundDetail(db, scope, query);
                    BsAudit.Log("card-report", "query", "card.report.fundDetail", null,
                        new { query.From, query.To, query.Types, query.Direction, query.DeptNos, query.Keyword, query.Page },
                        new { rows = payload.Rows.Count, total = payload.Total });
                    return BsApi.Ok(payload.ToBody());
                }
                catch (Exception ex)
                {
                    return ReportError(ex);
                }
            }
        }

        /// <summary>GET api/card/reports/fund-detail/summary：四类合计与净额。</summary>
        [HttpGet]
        [Route("fund-detail/summary")]
        [BsRequire("card:report:fundDetail:view")]
        public IHttpActionResult FundDetailSummary([FromUri] ReportQuery query)
        {
            using (var db = SqlAccess.Open())
            {
                IHttpActionResult error;
                var scope = PrepareRange(db, query, out error);
                if (error != null) return error;

                try
                {
                    var summary = CardReportBiz.FundSummary(db, scope, query);
                    return BsApi.Ok(summary);
                }
                catch (Exception ex)
                {
                    return ReportError(ex);
                }
            }
        }

        /// <summary>GET api/card/reports/fund-detail/export：导出。</summary>
        [HttpGet]
        [Route("fund-detail/export")]
        [BsRequire("card:report:fundDetail:export")]
        public IHttpActionResult FundDetailExport([FromUri] ReportQuery query)
        {
            return Export("card.report.fundDetail", null, query);
        }

        /* ================= 五、人员花名册（8.4） ================= */

        /// <summary>GET api/card/reports/roster：花名册分页查询。</summary>
        [HttpGet]
        [Route("roster")]
        [BsRequire("card:report:roster:view")]
        public IHttpActionResult Roster([FromUri] ReportQuery query)
        {
            using (var db = SqlAccess.Open())
            {
                query.Page = query.Page <= 0 ? 1 : query.Page;
                query.PageSize = query.PageSize <= 0 ? 50 : Math.Min(query.PageSize, 200);
                IHttpActionResult error;
                var scope = Prepare(db, query, "card.report.roster", out error);
                if (error != null) return error;

                try
                {
                    var payload = CardReportBiz.Roster(db, scope, query);
                    BsAudit.Log("card-report", "query", "card.report.roster", null,
                        new { query.DeptNos, query.IncludeDeleted, query.OnlyWithCard, query.Keyword, query.Page },
                        new { rows = payload.Rows.Count, total = payload.Total });
                    return BsApi.Ok(payload.ToBody());
                }
                catch (Exception ex)
                {
                    return ReportError(ex);
                }
            }
        }

        /// <summary>GET api/card/reports/roster/{personId}/qrcode：照片二维码缩略图。</summary>
        [HttpGet]
        [Route("roster/{personId:int}/qrcode")]
        [BsRequire("card:report:roster:view")]
        public IHttpActionResult RosterQr(int personId)
        {
            using (var db = SqlAccess.Open())
            {
                var bytes = CardReportBiz.RosterQr(db, personId);
                if (bytes == null || bytes.Length == 0) return NotFound();
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return ResponseMessage(response);
            }
        }

        /// <summary>GET api/card/reports/roster/export：导出 xlsx。</summary>
        [HttpGet]
        [Route("roster/export")]
        [BsRequire("card:report:roster:export")]
        public IHttpActionResult RosterExport([FromUri] ReportQuery query)
        {
            return Export("card.report.roster", null, query);
        }

        /* ================= 六、导出任务（10.1 第 15 项） ================= */

        /// <summary>GET api/card/reports/jobs/{jobNo}：导出任务进度。</summary>
        [HttpGet]
        [Route("jobs/{jobNo}")]
        [BsRequire(
            "card:report:cashier:export", "card:report:balance:export", "card:report:cardState:export",
            "card:report:fundDetail:export", "card:report:roster:export")]
        public IHttpActionResult Job(string jobNo = null)
        {
            using (var db = SqlAccess.Open())
            {
                var job = ReportJobService.Get(db, jobNo);
                if (job == null) return BsApi.Fail(HttpStatusCode.Conflict, "40906", "导出任务不存在或已过期");

                // 越权：只允许发起人本人或管理员查看（12.3）
                if (!CanAccess(db, job))
                    return BsApi.Forbidden("只能查看本人发起的导出任务");

                return BsApi.Ok(JobBody(job));
            }
        }

        /// <summary>GET api/card/reports/jobs/{jobNo}/download：下载导出文件。</summary>
        [HttpGet]
        [Route("jobs/{jobNo}/download")]
        [BsRequire(
            "card:report:cashier:export", "card:report:balance:export", "card:report:cardState:export",
            "card:report:fundDetail:export", "card:report:roster:export")]
        public IHttpActionResult JobDownload(string jobNo = null)
        {
            using (var db = SqlAccess.Open())
            {
                var job = ReportJobService.Get(db, jobNo);
                if (job == null) return BsApi.Fail(HttpStatusCode.Conflict, "40906", "导出任务不存在或已过期");
                if (!CanAccess(db, job)) return BsApi.Forbidden("只能下载本人发起的导出任务");
                if (job.Status != 2)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40906",
                        "任务尚未成功，当前状态：" + ReportJobService.StatusText(job.Status));
                if (job.ExpireTime != null && job.ExpireTime.Value < DateTime.Now)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40906", "导出文件已过期，请重新生成");
                // File_Path 只从任务记录读取，绝不接受前端传入，防止路径穿越（12.3）
                if (string.IsNullOrWhiteSpace(job.FilePath) || !File.Exists(job.FilePath))
                    return BsApi.Fail(HttpStatusCode.Conflict, "40907", "导出文件缺失，请重新生成");

                var bytes = File.ReadAllBytes(job.FilePath);
                BsAudit.Log("card-report", "download", job.ReportKey, job.JobNo, null,
                    new { job.RowCount, job.FileName });
                return FileContent(bytes, XlsxContentType,
                    string.IsNullOrWhiteSpace(job.FileName) ? "报表.xlsx" : job.FileName);
            }
        }

        /* ================= 公共实现 ================= */

        /// <summary>统一导出：同步直接回流，异步写任务并返回 jobNo（3.5、11.3）。</summary>
        private IHttpActionResult Export(string reportKey, string viewMode, ReportQuery query)
        {
            using (var db = SqlAccess.Open())
            {
                IHttpActionResult error;
                var scope = Prepare(db, query, reportKey, out error);
                if (error != null) return error;

                try
                {
                    var syncLimit = CardReportExport.SyncLimit(db);
                    var maxRows = CardReportExport.MaxRows(db);
                    var estimated = CardReportExport.EstimateRows(db, scope, reportKey, viewMode, query);

                    if (estimated > maxRows)
                    {
                        return BsApi.Fail(HttpStatusCode.Conflict, "40905", "导出结果超过 " + maxRows +
                            " 行，请按部门或缩短时间范围分批导出");
                    }

                    if (estimated == 0 || estimated <= syncLimit)
                    {
                        var payload = CardReportExport.Generate(db, scope, reportKey, viewMode, query);
                        var sheet = CardReportExport.BuildSheet(payload, query);
                        var bytes = CardXlsx.Build(payload.ReportName, sheet, null);
                        var fileName = CardReportExport.FileName(reportKey, query,
                            CardReportExport.IsSensitive(reportKey));

                        BsAudit.Log("card-report", "export", reportKey, "sync",
                            new { query.From, query.To, query.AsOf, query.DeptNos, viewMode },
                            new { rows = payload.Rows.Count, fileName });
                        return FileContent(bytes, XlsxContentType, fileName);
                    }

                    var job = ReportJobService.Create(db, reportKey, viewMode, query, CurrentUser, estimated);
                    BsAudit.Log("card-report", "export-async", reportKey, job.JobNo,
                        new { query.From, query.To, query.AsOf, query.DeptNos, viewMode },
                        new { rows = estimated });
                    return BsApi.Ok(new { jobNo = job.JobNo, rowCount = estimated, message = "数据量较大，已转为后台导出" });
                }
                catch (Exception ex)
                {
                    return ReportError(ex);
                }
            }
        }

        /// <summary>查询前置：依赖对象检查 + 数据权限。</summary>
        private ReportScope Prepare(SqlSession db, ReportQuery query, string reportKey, out IHttpActionResult error)
        {
            error = null;
            var missing = CardReportBiz.MissingObject(db, reportKey);
            if (missing != null)
            {
                error = BsApi.Fail(HttpStatusCode.Conflict, "40902",
                    "缺少报表数据库对象 " + missing + "，请先执行 CS 升级脚本（ST_CreateObject.SQL）");
                return null;
            }
            return ReportScope.Build(db, CurrentUser, query.DeptNos);
        }

        /// <summary>资金明细前置：除权限外还要校验时间跨度（40905）。</summary>
        private ReportScope PrepareRange(SqlSession db, ReportQuery query, out IHttpActionResult error)
        {
            error = null;
            var from = ReportUtil.ParseDate(query.From) ?? new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            var to = ReportUtil.ParseDate(query.To) ?? DateTime.Today;
            var message = ReportUtil.ValidateRange(from, to);
            if (message != null)
            {
                error = BsApi.Fail(HttpStatusCode.Conflict, "40905", message);
                return null;
            }
            query.From = ReportUtil.DateText(from);
            query.To = ReportUtil.DateText(to);
            return Prepare(db, query, "card.report.fundDetail", out error);
        }

        private static bool CanAccess(SqlSession db, ReportJobRow job)
        {
            var currentUser = CurrentUser;
            if (string.Equals(job.CreateUser, currentUser, StringComparison.OrdinalIgnoreCase)) return true;
            var roleNo = string.Empty;
            try
            {
                var raw = db.Scalar("SELECT TOP 1 Role_No FROM dbo.ST_UserInfo WHERE User_No = @u",
                    SqlSession.P("@u", currentUser)) as string;
                roleNo = (raw ?? string.Empty).Trim();
            }
            catch
            {
                roleNo = string.Empty;
            }
            return string.Equals(roleNo, "Administrators", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(currentUser, "Admin", StringComparison.OrdinalIgnoreCase);
        }

        private static Dictionary<string, object> JobBody(ReportJobRow job)
        {
            var body = new Dictionary<string, object>();
            body["jobNo"] = job.JobNo;
            body["reportKey"] = job.ReportKey;
            body["reportName"] = job.ReportName;
            body["status"] = job.Status;
            body["statusText"] = ReportJobService.StatusText(job.Status);
            body["rowCount"] = job.RowCount;
            body["fileName"] = job.FileName;
            body["fileSize"] = job.FileSize;
            body["errorMsg"] = job.ErrorMsg;
            body["createUser"] = job.CreateUser;
            body["createTime"] = job.CreateTime == null
                ? null : job.CreateTime.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            body["startTime"] = job.StartTime == null
                ? null : job.StartTime.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            body["finishTime"] = job.FinishTime == null
                ? null : job.FinishTime.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            body["expireTime"] = job.ExpireTime == null
                ? null : job.ExpireTime.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            body["downloadUrl"] = job.Status == 2 ? "/api/card/reports/jobs/" + job.JobNo + "/download" : null;
            return body;
        }

        /// <summary>异常映射：超时 40903、扫描行数 40908、其余按 500 返回（10.3）。</summary>
        private static IHttpActionResult ReportError(Exception ex)
        {
            var scanLimit = ex as ReportScanLimitException;
            if (scanLimit != null)
                return BsApi.Fail(HttpStatusCode.Conflict, "40908", scanLimit.Message);
            var exportError = ex as ReportExportException;
            if (exportError != null)
                return BsApi.Fail(HttpStatusCode.Conflict, exportError.Code, exportError.Message);
            var sql = ex as SqlException;
            if (sql != null && sql.Number == -2)
                return BsApi.Fail(HttpStatusCode.Conflict, "40903", "统计超时，请缩小日期范围");

            return BsApi.Fail(HttpStatusCode.InternalServerError, "40999", "报表查询失败：" + ex.Message);
        }

        /// <summary>文件流回流：中文文件名走 RFC 5987，避免头部校验抛异常。</summary>
        /// <remarks>
        /// 本控制器所有动作统一返回 IHttpActionResult，因此这里用 ResponseMessage 包装，
        /// 不能直接返回 HttpResponseMessage（那样与动作签名不兼容，编译不过）。
        /// </remarks>
        private IHttpActionResult FileContent(byte[] bytes, string contentType, string fileName)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

            var safeName = string.IsNullOrWhiteSpace(fileName) ? "export" : fileName;
            var ascii = new string(safeName.Select(c => c <= 127 ? c : '_').ToArray());
            var header = "attachment; filename=\"" + ascii + "\"; filename*=UTF-8''" + Uri.EscapeDataString(safeName);
            response.Content.Headers.TryAddWithoutValidation("Content-Disposition", header);
            return ResponseMessage(response);
        }
    }
}
