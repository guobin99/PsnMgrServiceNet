using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Http;
using PsnMgr.Bs;
using PsnMgrService.Services.Attendance;

namespace PsnMgr.Controllers.Attendance
{
    /// <summary>二进制文件下载结果（Content-Disposition 支持中文文件名 RFC 5987）。</summary>
    public sealed class BsBinaryFileResult : IHttpActionResult
    {
        private readonly byte[] _bytes;
        private readonly string _fileName;
        private readonly string _contentType;

        public BsBinaryFileResult(byte[] bytes, string fileName, string contentType)
        {
            _bytes = bytes ?? new byte[0];
            _fileName = string.IsNullOrWhiteSpace(fileName) ? "download.bin" : fileName;
            _contentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;
        }

        public Task<HttpResponseMessage> ExecuteAsync(CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            var content = new ByteArrayContent(_bytes);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(_contentType);
            content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
            {
                FileNameStar = _fileName,
                FileName = Uri.EscapeDataString(_fileName)
            };
            content.Headers.ContentLength = _bytes.Length;
            response.Content = content;
            return Task.FromResult(response);
        }
    }

    /// <summary>
    /// 考勤管理-考勤数据 RESTful 接口（6 模块 / 34 接口 + meta / 文件下载），.NET Framework Web API 2 版。
    /// 与 NetCore AttendanceDataController 一一对应，业务全部委托 Services/Attendance 共享层。
    /// </summary>
    [RoutePrefix("api/attendance/data")]
    public class BsAttendanceDataController : ApiController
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


        [HttpGet]
        [Route("meta")]
        [BsRequire("attendance:download:view", "attendance:raw:view", "attendance:out:view", "attendance:daily:view", "attendance:history:view", "attendance:biometric:view", "attendance:report:daily", "attendance:report:month", "attendance:report:year")]
        public IHttpActionResult Meta() => Envelope(KqDataMeta.Meta(KqAccount, CurrentUser));

        /* ==================== 1. 考勤数据导入与整理 ==================== */

        [HttpGet]
        [Route("download/service-status")]
        [BsRequire("attendance:download:view", "attendance:download:import", "attendance:download:deal")]
        public IHttpActionResult ServiceStatus() => Envelope(KqDataImport.ServiceStatus(KqAccount));

        [HttpPost]
        [Route("download/import")]
        [BsRequire("attendance:download:import")]
        public IHttpActionResult Import(bool preview = false)
        {
            byte[] bytes = null; string content = null; string fileName = null; string formatConfig = null;
            var http = HttpContext.Current;
            if (http != null && http.Request != null && http.Request.ContentType != null
                && http.Request.ContentType.IndexOf("multipart/form-data", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var files = http.Request.Files;
                if (files != null && files.Count > 0)
                {
                    HttpPostedFile f = files["file"] ?? files[0];
                    if (f != null && f.ContentLength > 0)
                    {
                        using (var ms = new MemoryStream())
                        {
                            f.InputStream.CopyTo(ms);
                            bytes = ms.ToArray();
                        }
                        fileName = Path.GetFileName(f.FileName);
                    }
                }
                content = http.Request.Form["content"];
                if (string.IsNullOrEmpty(fileName)) fileName = http.Request.Form["fileName"];
                formatConfig = http.Request.Form["formatConfig"];
                var pv = http.Request.Form["preview"];
                if (pv == "1" || string.Equals(pv, "true", StringComparison.OrdinalIgnoreCase)) preview = true;
            }
            else
            {
                var stream = http != null && http.Request != null ? http.Request.InputStream : null;
                if (stream != null)
                {
                    if (stream.CanSeek) stream.Position = 0;
                    using (var ms = new MemoryStream()) { stream.CopyTo(ms); var all = ms.ToArray(); content = KqCommon.DecodeText(all); }
                }
                if (!string.IsNullOrWhiteSpace(content))
                {
                    var body = KqCommon.JsonParse<KqImportBody>(content, null);
                    if (body != null && (body.Content != null || body.FileName != null)) { content = body.Content; fileName = body.FileName; preview = preview || body.Preview; formatConfig = body.FormatConfig; }
                }
            }
            return Envelope(KqDataImport.Import(KqAccount, CurrentUser, fileName, bytes, content, preview, formatConfig));
        }

        [HttpGet]
        [Route("download/import-format")]
        [BsRequire("attendance:download:import")]
        public IHttpActionResult GetImportFormat() => Envelope(KqImportFormat.GetConfig(KqAccount));

        [HttpPost]
        [Route("download/import-format")]
        [BsRequire("attendance:download:import")]
        public IHttpActionResult SaveImportFormat()
        {
            var http = HttpContext.Current;
            string bodyText = null;
            if (http != null && http.Request != null && http.Request.InputStream != null)
            {
                var stream = http.Request.InputStream;
                if (stream.CanSeek) stream.Position = 0;
                using (var ms = new MemoryStream()) { stream.CopyTo(ms); bodyText = KqCommon.DecodeText(ms.ToArray()); }
            }
            return Envelope(KqImportFormat.SaveConfig(KqAccount, CurrentUser, bodyText));
        }

        [HttpPost]
        [Route("download/import/preview")]
        [BsRequire("attendance:download:import")]
        public IHttpActionResult ImportPreview() => Import(true);

        [HttpPost]
        [Route("download/deal/preview")]
        [BsRequire("attendance:download:deal")]
        public IHttpActionResult DealPreview(KqDealRequest req) => Envelope(KqDataImport.DealPreview(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("download/deal")]
        [BsRequire("attendance:download:deal")]
        public IHttpActionResult Deal(KqDealRequest req) => Envelope(KqDataImport.Deal(KqAccount, CurrentUser, req));

        [HttpGet]
        [Route("download/records")]
        [BsRequire("attendance:download:view", "attendance:download:import", "attendance:download:deal")]
        public IHttpActionResult DownloadRecords(int page = 1, int pageSize = 20)
            => Envelope(KqDataQuery.RawList(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

        [HttpGet]
        [Route("download/jobs")]
        [BsRequire("attendance:download:view", "attendance:download:import", "attendance:download:deal")]
        public IHttpActionResult DownloadJobs(string mode = null, int page = 1, int pageSize = 20)
            => Envelope(KqDataImport.Jobs(KqAccount, CurrentUser, mode, page, pageSize));

        /* ==================== 2. 原始刷卡数据 ==================== */

        [HttpGet]
        [Route("raw")]
        [BsRequire("attendance:raw:view")]
        public IHttpActionResult Raw(int page = 1, int pageSize = 20)
            => Envelope(KqDataQuery.RawList(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

        [HttpGet]
        [Route("raw/summary")]
        [BsRequire("attendance:raw:view")]
        public IHttpActionResult RawSummary() => Envelope(KqDataQuery.RawSummary(KqAccount, CurrentUser, QueryFilter()));

        [HttpGet]
        [Route("raw/by-person")]
        [BsRequire("attendance:raw:view")]
        public IHttpActionResult RawByPerson(int? personId = null, string cardNo = null, string date = null)
            => Envelope(KqDataQuery.RawByPerson(KqAccount, CurrentUser, personId, cardNo, date));

        [HttpPost]
        [Route("raw/export")]
        [BsRequire("attendance:raw:view")]
        public IHttpActionResult RawExport(KqFilterRequest filter)
            => Envelope(KqJobs.CreateExport(KqAccount, CurrentUser, "KqRaw", filter ?? QueryFilter(), "csv", "原始刷卡数据"));

        /* ==================== 3. 外进外出数据 ==================== */

        [HttpGet]
        [Route("inout")]
        [BsRequire("attendance:out:view")]
        public IHttpActionResult InOut(int page = 1, int pageSize = 20)
            => Envelope(KqDataQuery.InOutList(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

        [HttpGet]
        [Route("inout/summary")]
        [BsRequire("attendance:out:view")]
        public IHttpActionResult InOutSummary() => Envelope(KqDataQuery.InOutSummary(KqAccount, CurrentUser, QueryFilter()));

        [HttpPost]
        [Route("inout/export")]
        [BsRequire("attendance:out:view")]
        public IHttpActionResult InOutExport(KqFilterRequest filter)
            => Envelope(KqJobs.CreateExport(KqAccount, CurrentUser, "KqInOut", filter ?? QueryFilter(), "csv", "外进外出数据"));

        [HttpPost]
        [Route("inout/rebuild")]
        [BsRequire("attendance:download:deal")]
        public IHttpActionResult InOutRebuild(KqDealRequest req) => Envelope(KqDataImport.Deal(KqAccount, CurrentUser, req));

        /* ==================== 4. 每日考勤与重算 ==================== */

        [HttpGet]
        [Route("daily")]
        [BsRequire("attendance:daily:view", "attendance:daily:calc")]
        public IHttpActionResult Daily(int page = 1, int pageSize = 20)
            => Envelope(KqDataQuery.DailyList(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

        [HttpGet]
        [Route("daily/summary")]
        [BsRequire("attendance:daily:view", "attendance:daily:calc")]
        public IHttpActionResult DailySummary() => Envelope(KqDataQuery.DailySummary(KqAccount, CurrentUser, QueryFilter()));

        [HttpPost]
        [Route("daily/calc/preview")]
        [BsRequire("attendance:daily:calc")]
        public IHttpActionResult CalcPreview(KqCalcRequest req) => Envelope(KqDataDailyCalc.CalcPreview(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("daily/calc")]
        [BsRequire("attendance:daily:calc")]
        public IHttpActionResult CalcCreate(KqCalcRequest req) => Envelope(KqDataDailyCalc.CreateCalc(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("daily/export")]
        [BsRequire("attendance:daily:view", "attendance:daily:calc")]
        public IHttpActionResult DailyExport(KqFilterRequest filter)
            => Envelope(KqJobs.CreateExport(KqAccount, CurrentUser, "KqDailyData", filter ?? QueryFilter(), "csv", "每日考勤"));

        /* ==================== 5. 历史考勤 ==================== */

        [HttpGet]
        [Route("history/accounts")]
        [BsRequire("attendance:history:view")]
        public IHttpActionResult HistoryAccounts() => Envelope(KqDataQuery.HistoryAccounts(CurrentUser));

        [HttpGet]
        [Route("history/daily")]
        [BsRequire("attendance:history:view")]
        public IHttpActionResult HistoryDaily(int page = 1, int pageSize = 20)
            => Envelope(KqDataQuery.HistoryDaily(KqAccount, CurrentUser, QueryFilter(), page, pageSize));

        [HttpGet]
        [Route("history/person-day")]
        [BsRequire("attendance:history:view")]
        public IHttpActionResult HistoryPersonDay(int personId = 0, string date = null)
            => Envelope(KqDataQuery.HistoryPersonDay(KqAccount, CurrentUser, personId, date));

        [HttpPost]
        [Route("history/export")]
        [BsRequire("attendance:history:view")]
        public IHttpActionResult HistoryExport(KqFilterRequest filter)
            => Envelope(KqJobs.CreateExport(KqAccount, CurrentUser, "KqHistory", filter ?? QueryFilter(), "csv", "历史考勤"));

        /* ==================== 6. 生物识别考勤机管理 ==================== */

        [HttpGet]
        [Route("biometric/terminals")]
        [BsRequire("attendance:biometric:view", "attendance:biometric:sync", "attendance:biometric:delete")]
        public IHttpActionResult BioTerminals(string keyword = null, int? mocType = null, int? online = null)
            => Envelope(KqDataBio.Terminals(KqAccount, CurrentUser, keyword, mocType, online));

        [HttpGet]
        [Route("biometric/terminals/{mocNo}")]
        [BsRequire("attendance:biometric:view", "attendance:biometric:sync", "attendance:biometric:delete")]
        public IHttpActionResult BioTerminalDetail(string mocNo) => Envelope(KqDataBio.TerminalDetail(KqAccount, CurrentUser, mocNo));

        [HttpGet]
        [Route("biometric/persons")]
        [BsRequire("attendance:biometric:view", "attendance:biometric:sync", "attendance:biometric:delete")]
        public IHttpActionResult BioPersons(int? deptId = null, string personIds = null, string keyword = null, bool? missingOnly = null, bool includeLeft = false, int page = 1, int pageSize = 50)
            => Envelope(KqDataBio.Persons(KqAccount, CurrentUser, deptId, KqCommon.ParseIntList(personIds), keyword, missingOnly, includeLeft, page, pageSize));

        [HttpPost]
        [Route("biometric/sync/preview")]
        [BsRequire("attendance:biometric:sync")]
        public IHttpActionResult BioSyncPreview(KqBioSyncRequest req) => Envelope(KqDataBio.SyncPreview(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("biometric/terminals/{mocNo}/sync")]
        [BsRequire("attendance:biometric:sync")]
        public IHttpActionResult BioSync(string mocNo, KqBioSyncRequest req) => Envelope(KqDataBio.Sync(KqAccount, CurrentUser, req ?? new KqBioSyncRequest(), mocNo));

        [HttpPost]
        [Route("biometric/terminals/batch-sync")]
        [BsRequire("attendance:biometric:sync")]
        public IHttpActionResult BioBatchSync(KqBioSyncRequest req) => Envelope(KqDataBio.BatchSync(KqAccount, CurrentUser, req));

        [HttpGet]
        [Route("biometric/logs")]
        [BsRequire("attendance:biometric:view", "attendance:biometric:sync", "attendance:biometric:delete")]
        public IHttpActionResult BioLogs(string mocNo = null, int? opType = null, string dateBgn = null, string dateEnd = null, int page = 1, int pageSize = 20)
            => Envelope(KqDataBio.Logs(KqAccount, mocNo, opType, dateBgn, dateEnd, page, pageSize));

        [HttpPost]
        [Route("biometric/readback")]
        [BsRequire("attendance:download:import")]
        public IHttpActionResult BioReadback(KqBioSyncRequest req) => Envelope(KqDataBio.Readback(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("biometric/collect-offline")]
        [BsRequire("attendance:download:import")]
        public IHttpActionResult BioCollectOffline(KqBioSyncRequest req) => Envelope(KqDataBio.CollectOffline(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("biometric/download-persons")]
        [BsRequire("attendance:biometric:sync")]
        public IHttpActionResult BioDownloadPersons(KqBioSyncRequest req) => Envelope(KqDataBio.DownloadPersons(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("biometric/clear")]
        [BsRequire("attendance:biometric:delete")]
        public IHttpActionResult BioClear(KqBioSyncRequest req) => Envelope(KqDataBio.ClearPersons(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("biometric/remove")]
        [BsRequire("attendance:biometric:delete")]
        public IHttpActionResult BioRemove(KqBioSyncRequest req) => Envelope(KqDataBio.Remove(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("biometric/persons/unenroll")]
        [BsRequire("attendance:biometric:delete")]
        public IHttpActionResult BioUnenroll(KqBioSyncRequest req) => Envelope(KqDataBio.Unenroll(KqAccount, CurrentUser, req));

        [HttpPost]
        [Route("biometric/persons/user-type")]
        [BsRequire("attendance:biometric:sync")]
        public IHttpActionResult BioSetUserType(KqBioSyncRequest req) => Envelope(KqDataBio.SetUserType(KqAccount, CurrentUser, req));

        [HttpGet]
        [Route("biometric/name-logs")]
        [BsRequire("attendance:biometric:view", "attendance:biometric:sync", "attendance:biometric:delete")]
        public IHttpActionResult BioNameLogs(string mocNo = null, string from = null, int? state = null, string keyword = null, int page = 1, int pageSize = 50)
            => Envelope(KqDataBio.NameLogs(KqAccount, CurrentUser, mocNo, from, state, keyword, page, pageSize));

        [HttpPost]
        [Route("biometric/name-logs/retry")]
        [BsRequire("attendance:biometric:sync")]
        public IHttpActionResult BioNameRetry(KqBioSyncRequest req) => Envelope(KqDataBio.NameRetry(KqAccount, CurrentUser, req));

        /* ==================== 通用作业 ==================== */

        [HttpGet]
        [Route("jobs/{jobId}")]
        [BsRequire("attendance:download:view", "attendance:raw:view", "attendance:out:view", "attendance:daily:view", "attendance:history:view", "attendance:biometric:view", "attendance:report:daily", "attendance:report:month", "attendance:report:year")]
        public IHttpActionResult JobGet(string jobId) => Envelope(KqJobs.GetJob(jobId, CurrentUser));

        [HttpPost]
        [Route("jobs/{jobId}/cancel")]
        [BsRequire("attendance:download:import", "attendance:download:deal", "attendance:daily:calc", "attendance:biometric:sync", "attendance:download:view", "attendance:report:month:calc", "attendance:report:year:total")]
        public IHttpActionResult JobCancel(string jobId) => Envelope(KqJobs.CancelJob(jobId, CurrentUser));

        [HttpGet]
        [Route("jobs/{jobId}/download")]
        [BsRequire("attendance:download:view", "attendance:raw:view", "attendance:out:view", "attendance:daily:view", "attendance:history:view", "attendance:biometric:view", "attendance:report:daily", "attendance:report:month", "attendance:report:year")]
        public IHttpActionResult JobDownload(string jobId) => Envelope(KqJobs.Download(jobId));

        [HttpGet]
        [Route("jobs/file/{fileName}")]
        [BsRequire("attendance:biometric:delete")]
        public IHttpActionResult BioFileDownload(string fileName) => Envelope(KqDataBio.DownloadFile(fileName));
    }
}
