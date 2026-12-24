using System.Net;
using System.Net.Http;
using System.Web.Http;
using PsnMgr.Bs;
using PsnMgrService.Services.Attendance;

namespace PsnMgr.Controllers.Attendance
{
    /// <summary>
    /// 考勤管理-异常处理 RESTful 接口（6 模块 / 40 接口 + 解锁、元数据、编辑上下文辅助接口），.NET Framework Web API 2 版。
    /// 业务规则位于 Services/Attendance 共享层（与 NetCore 同一份源码），本控制器只做路由、鉴权与信封转换。
    /// </summary>
    [RoutePrefix("api/attendance")]
    public class BsAttendanceExceptionController : ApiController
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
            return new BsJsonResult((HttpStatusCode)result.Status, new BsEnvelope
            {
                Code = result.Code,
                Message = result.Message,
                Data = result.Data,
                Warning = result.Warning,
            });
        }

    /* ==================== 请假登记（7） ==================== */

    [HttpGet]
    [Route("leaves")]
    [BsRequire("attendance:leave:view", "attendance:leave:create", "attendance:leave:update", "attendance:leave:delete", "attendance:leave:batch")]
    public IHttpActionResult Leaves(int? deptId = null, string dateBgn = null, string dateEnd = null, string keyword = null,
        string kindNo = null, string source = null, int? auditState = null, int? personId = null,
        int page = 1, int pageSize = 20)
        => Envelope(AttendanceExceptionLeaves.List(KqAccount, CurrentUser, deptId, dateBgn, dateEnd, keyword, kindNo, source, auditState, personId, page, pageSize));

    [HttpGet]
    [Route("leaves/{id}")]
    [BsRequire("attendance:leave:view", "attendance:leave:create", "attendance:leave:update", "attendance:leave:delete", "attendance:leave:batch")]
    public IHttpActionResult LeaveDetail(int id) => Envelope(AttendanceExceptionLeaves.Get(id));

    [HttpPost]
    [Route("leaves")]
    [BsRequire("attendance:leave:create")]
    public IHttpActionResult CreateLeave(AttLeaveRequest request) => Envelope(AttendanceExceptionLeaves.Create(request, KqAccount, CurrentUser));

    [HttpPut]
    [Route("leaves/{id}")]
    [BsRequire("attendance:leave:update")]
    public IHttpActionResult UpdateLeave(int id, AttLeaveRequest request, string unlockToken = null)
        => Envelope(AttendanceExceptionLeaves.Update(id, request, KqAccount, CurrentUser, unlockToken));

    [HttpDelete]
    [Route("leaves/{id}")]
    [BsRequire("attendance:leave:delete")]
    public IHttpActionResult DeleteLeave(int id, bool confirm = false, string unlockToken = null)
        => Envelope(AttendanceExceptionLeaves.Delete(id, new AttExceptionDeleteRequest { Confirm = confirm }, KqAccount, CurrentUser, unlockToken));

    [HttpPost]
    [Route("leaves/batch/preview")]
    [BsRequire("attendance:leave:batch")]
    public IHttpActionResult LeavesBatchPreview(AttLeaveBatchRequest request) => Envelope(AttendanceExceptionLeaves.BatchPreview(request, KqAccount, CurrentUser));

    [HttpPost]
    [Route("leaves/batch")]
    [BsRequire("attendance:leave:batch")]
    public IHttpActionResult LeavesBatch(AttLeaveBatchRequest request) => Envelope(AttendanceExceptionLeaves.Batch(request, KqAccount, CurrentUser));

    /* ==================== 班次调整（8） ==================== */

    [HttpGet]
    [Route("class-adjustments")]
    [BsRequire("attendance:adjust:view", "attendance:adjust:update", "attendance:adjust:batch")]
    public IHttpActionResult ClassAdjustments(int? deptId = null, string dateBgn = null, string dateEnd = null, string keyword = null,
        string classNo = null, string source = null, int? auditState = null, int? personId = null,
        int page = 1, int pageSize = 20)
        => Envelope(AttendanceExceptionClassAdjust.List(KqAccount, CurrentUser, deptId, dateBgn, dateEnd, keyword, classNo, source, auditState, personId, page, pageSize));

    [HttpPost]
    [Route("class-adjustments")]
    [BsRequire("attendance:adjust:update")]
    public IHttpActionResult CreateClassAdjustment(AttClassAdjustRequest request) => Envelope(AttendanceExceptionClassAdjust.Create(request, KqAccount, CurrentUser));

    [HttpPut]
    [Route("class-adjustments/{id}")]
    [BsRequire("attendance:adjust:update")]
    public IHttpActionResult UpdateClassAdjustment(int id, AttClassAdjustRequest request, string unlockToken = null)
        => Envelope(AttendanceExceptionClassAdjust.Update(id, request, KqAccount, CurrentUser, unlockToken));

    [HttpDelete]
    [Route("class-adjustments/{id}")]
    [BsRequire("attendance:adjust:update")]
    public IHttpActionResult DeleteClassAdjustment(int id, string unlockToken = null)
        => Envelope(AttendanceExceptionClassAdjust.Delete(id, new AttExceptionDeleteRequest(), KqAccount, CurrentUser, unlockToken));

    [HttpGet]
    [Route("class-adjustments/calendar")]
    [BsRequire("attendance:adjust:view", "attendance:adjust:update", "attendance:adjust:batch")]
    public IHttpActionResult ClassAdjustmentCalendar(string startDate = null, int? deptId = null, string keyword = null, int limit = 200)
        => Envelope(AttendanceExceptionClassAdjust.Calendar(KqAccount, CurrentUser, startDate, deptId, keyword, limit));

    [HttpPost]
    [Route("class-adjustments/batch/preview")]
    [BsRequire("attendance:adjust:batch")]
    public IHttpActionResult ClassAdjustmentBatchPreview(AttClassAdjustBatchRequest request) => Envelope(AttendanceExceptionClassAdjust.BatchPreview(request, KqAccount, CurrentUser));

    [HttpPost]
    [Route("class-adjustments/batch")]
    [BsRequire("attendance:adjust:batch")]
    public IHttpActionResult ClassAdjustmentBatch(AttClassAdjustBatchRequest request) => Envelope(AttendanceExceptionClassAdjust.Batch(request, KqAccount, CurrentUser));

    [HttpPost]
    [Route("class-adjustments/batch/delete")]
    [BsRequire("attendance:adjust:batch")]
    public IHttpActionResult ClassAdjustmentBatchDelete(AttClassBatchDeleteRequest request) => Envelope(AttendanceExceptionClassAdjust.BatchDelete(request, KqAccount, CurrentUser));

    /* ==================== 调休补班（6） ==================== */

    [HttpGet]
    [Route("rest-adjustments")]
    [BsRequire("attendance:makeup:view", "attendance:makeup:create", "attendance:makeup:update", "attendance:makeup:delete", "attendance:makeup:batch")]
    public IHttpActionResult RestAdjustments(int? deptId = null, string dateBgn = null, string dateEnd = null, string keyword = null,
        int? adjustClass = null, string source = null, int? auditState = null, int? personId = null,
        int page = 1, int pageSize = 20)
        => Envelope(AttendanceExceptionRest.List(KqAccount, CurrentUser, deptId, dateBgn, dateEnd, keyword, adjustClass, source, auditState, personId, page, pageSize));

    [HttpPost]
    [Route("rest-adjustments")]
    [BsRequire("attendance:makeup:create")]
    public IHttpActionResult CreateRestAdjustment(AttRestAdjustRequest request) => Envelope(AttendanceExceptionRest.Create(request, KqAccount, CurrentUser));

    [HttpPut]
    [Route("rest-adjustments/{id}")]
    [BsRequire("attendance:makeup:update")]
    public IHttpActionResult UpdateRestAdjustment(int id, AttRestAdjustRequest request, string unlockToken = null)
        => Envelope(AttendanceExceptionRest.Update(id, request, KqAccount, CurrentUser, unlockToken));

    [HttpDelete]
    [Route("rest-adjustments/{id}")]
    [BsRequire("attendance:makeup:delete")]
    public IHttpActionResult DeleteRestAdjustment(int id, string unlockToken = null)
        => Envelope(AttendanceExceptionRest.Delete(id, new AttExceptionDeleteRequest(), KqAccount, CurrentUser, unlockToken));

    [HttpPost]
    [Route("rest-adjustments/batch/preview")]
    [BsRequire("attendance:makeup:batch")]
    public IHttpActionResult RestBatchPreview(AttRestBatchRequest request) => Envelope(AttendanceExceptionRest.BatchPreview(request, KqAccount, CurrentUser));

    [HttpPost]
    [Route("rest-adjustments/batch")]
    [BsRequire("attendance:makeup:batch")]
    public IHttpActionResult RestBatch(AttRestBatchRequest request) => Envelope(AttendanceExceptionRest.Batch(request, KqAccount, CurrentUser));

    /* ==================== 加班登记（4） ==================== */

    [HttpGet]
    [Route("overtimes")]
    [BsRequire("attendance:overtime:view", "attendance:overtime:create", "attendance:overtime:update", "attendance:overtime:delete", "attendance:overtime:batch")]
    public IHttpActionResult Overtimes(int? deptId = null, string dateBgn = null, string dateEnd = null, string keyword = null,
        string source = null, int? auditState = null, int? personId = null, int page = 1, int pageSize = 20)
        => Envelope(AttendanceExceptionOvertime.List(KqAccount, CurrentUser, deptId, dateBgn, dateEnd, keyword, source, auditState, personId, page, pageSize));

    [HttpPost]
    [Route("overtimes")]
    [BsRequire("attendance:overtime:create")]
    public IHttpActionResult CreateOvertime(AttOvertimeRequest request) => Envelope(AttendanceExceptionOvertime.Create(request, KqAccount, CurrentUser));

    [HttpPut]
    [Route("overtimes/{id}")]
    [BsRequire("attendance:overtime:update")]
    public IHttpActionResult UpdateOvertime(int id, AttOvertimeRequest request, string unlockToken = null)
        => Envelope(AttendanceExceptionOvertime.Update(id, request, KqAccount, CurrentUser, unlockToken));

    [HttpDelete]
    [Route("overtimes/{id}")]
    [BsRequire("attendance:overtime:delete")]
    public IHttpActionResult DeleteOvertime(int id, string unlockToken = null)
        => Envelope(AttendanceExceptionOvertime.Delete(id, new AttExceptionDeleteRequest(), KqAccount, CurrentUser, unlockToken));

    [HttpPost]
    [Route("overtimes/batch/preview")]
    [BsRequire("attendance:overtime:batch")]
    public IHttpActionResult OvertimeBatchPreview(AttExtraBatchRequest request) => Envelope(AttendanceExceptionOvertime.BatchPreview(request, KqAccount, CurrentUser));

    [HttpPost]
    [Route("overtimes/batch")]
    [BsRequire("attendance:overtime:batch")]
    public IHttpActionResult OvertimeBatch(AttExtraBatchRequest request) => Envelope(AttendanceExceptionOvertime.Batch(request, KqAccount, CurrentUser));

    /* ==================== 增补刷卡（6） ==================== */

    [HttpGet]
    [Route("supplies")]
    [BsRequire("attendance:makeupCard:view", "attendance:makeupCard:create", "attendance:makeupCard:update", "attendance:makeupCard:delete", "attendance:makeupCard:batch")]
    public IHttpActionResult Supplies(int? deptId = null, string dateBgn = null, string dateEnd = null, string keyword = null,
        int? supplyClass = null, string source = null, int? auditState = null, int? personId = null,
        int page = 1, int pageSize = 20)
        => Envelope(AttendanceExceptionSupply.List(KqAccount, CurrentUser, deptId, dateBgn, dateEnd, keyword, supplyClass, source, auditState, personId, page, pageSize));

    [HttpGet]
    [Route("supplies/pending-applies")]
    [BsRequire("attendance:makeupCard:view", "attendance:makeupCard:create", "attendance:makeupCard:update", "attendance:makeupCard:delete", "attendance:apply:audit")]
    public IHttpActionResult PendingSupplyApplies() => Envelope(AttendanceExceptionSupply.PendingApplies());

    [HttpGet]
    [Route("supplies/{id}")]
    [BsRequire("attendance:makeupCard:view", "attendance:makeupCard:create", "attendance:makeupCard:update", "attendance:makeupCard:delete")]
    public IHttpActionResult SupplyDetail(int id) => Envelope(AttendanceExceptionSupply.Get(id));

    [HttpPost]
    [Route("supplies")]
    [BsRequire("attendance:makeupCard:create")]
    public IHttpActionResult CreateSupply(AttSupplyRequest request) => Envelope(AttendanceExceptionSupply.Create(request, KqAccount, CurrentUser));

    [HttpPut]
    [Route("supplies/{id}")]
    [BsRequire("attendance:makeupCard:update")]
    public IHttpActionResult UpdateSupply(int id, AttSupplyRequest request, string unlockToken = null)
        => Envelope(AttendanceExceptionSupply.Update(id, request, KqAccount, CurrentUser, unlockToken));

    [HttpDelete]
    [Route("supplies/{id}")]
    [BsRequire("attendance:makeupCard:delete")]
    public IHttpActionResult DeleteSupply(int id, bool confirm = false, string unlockToken = null)
        => Envelope(AttendanceExceptionSupply.Delete(id, new AttExceptionDeleteRequest { Confirm = confirm }, KqAccount, CurrentUser, unlockToken));

    [HttpPost]
    [Route("supplies/batch/preview")]
    [BsRequire("attendance:makeupCard:batch")]
    public IHttpActionResult SupplyBatchPreview(AttExtraBatchRequest request) => Envelope(AttendanceExceptionSupply.BatchPreview(request, KqAccount, CurrentUser));

    [HttpPost]
    [Route("supplies/batch")]
    [BsRequire("attendance:makeupCard:batch")]
    public IHttpActionResult SupplyBatch(AttExtraBatchRequest request) => Envelope(AttendanceExceptionSupply.Batch(request, KqAccount, CurrentUser));

    /* ==================== 补出勤补加班（4） ==================== */

    [HttpGet]
    [Route("fills")]
    [BsRequire("attendance:supplement:view", "attendance:supplement:create", "attendance:supplement:update", "attendance:supplement:delete", "attendance:supplement:batch")]
    public IHttpActionResult Fills(int? deptId = null, string dateBgn = null, string dateEnd = null, string keyword = null,
        int? fillClass = null, string source = null, int? auditState = null, int? personId = null,
        int page = 1, int pageSize = 20)
        => Envelope(AttendanceExceptionFill.List(KqAccount, CurrentUser, deptId, dateBgn, dateEnd, keyword, fillClass, source, auditState, personId, page, pageSize));

    [HttpPost]
    [Route("fills")]
    [BsRequire("attendance:supplement:create")]
    public IHttpActionResult CreateFill(AttFillRequest request) => Envelope(AttendanceExceptionFill.Create(request, KqAccount, CurrentUser));

    [HttpPut]
    [Route("fills/{id}")]
    [BsRequire("attendance:supplement:update")]
    public IHttpActionResult UpdateFill(int id, AttFillRequest request, string unlockToken = null)
        => Envelope(AttendanceExceptionFill.Update(id, request, KqAccount, CurrentUser, unlockToken));

    [HttpDelete]
    [Route("fills/{id}")]
    [BsRequire("attendance:supplement:delete")]
    public IHttpActionResult DeleteFill(int id, string unlockToken = null)
        => Envelope(AttendanceExceptionFill.Delete(id, new AttExceptionDeleteRequest(), KqAccount, CurrentUser, unlockToken));

    [HttpPost]
    [Route("fills/batch/preview")]
    [BsRequire("attendance:supplement:batch")]
    public IHttpActionResult FillBatchPreview(AttExtraBatchRequest request) => Envelope(AttendanceExceptionFill.BatchPreview(request, KqAccount, CurrentUser));

    [HttpPost]
    [Route("fills/batch")]
    [BsRequire("attendance:supplement:batch")]
    public IHttpActionResult FillBatch(AttExtraBatchRequest request) => Envelope(AttendanceExceptionFill.Batch(request, KqAccount, CurrentUser));

    /* ==================== 申请审批（3） ==================== */

    [HttpGet]
    [Route("applies")]
    [BsRequire("attendance:apply:audit", "attendance:leave:view", "attendance:makeupCard:view", "attendance:adjust:view", "attendance:makeup:view", "attendance:overtime:view", "attendance:supplement:view")]
    public IHttpActionResult Applies(int? status = null, string type = null, string keyword = null,
        string dateBgn = null, string dateEnd = null, int page = 1, int pageSize = 20)
        => Envelope(AttendanceExceptionApplies.List(KqAccount, status, type, keyword, dateBgn, dateEnd, page, pageSize));

    [HttpPost]
    [Route("applies/{applyNo}/approve")]
    [BsRequire("attendance:apply:audit")]
    public IHttpActionResult ApproveApply(string applyNo, AttApplyAuditRequest request)
        => Envelope(AttendanceExceptionApplies.Approve(applyNo, request ?? new AttApplyAuditRequest(), KqAccount, CurrentUser));

    [HttpPost]
    [Route("applies/{applyNo}/reject")]
    [BsRequire("attendance:apply:audit")]
    public IHttpActionResult RejectApply(string applyNo, AttApplyAuditRequest request)
        => Envelope(AttendanceExceptionApplies.Reject(applyNo, request ?? new AttApplyAuditRequest(), KqAccount, CurrentUser));

    /* ==================== 批量作业（2） ==================== */

    [HttpGet]
    [Route("batch-jobs/{jobId}")]
    [BsRequire("attendance:leave:view", "attendance:adjust:view", "attendance:makeup:view", "attendance:overtime:view", "attendance:makeupCard:view", "attendance:supplement:view", "attendance:leave:batch", "attendance:adjust:batch", "attendance:makeup:batch", "attendance:overtime:batch", "attendance:makeupCard:batch", "attendance:supplement:batch")]
    public IHttpActionResult BatchJob(long jobId) => Envelope(AttendanceExceptionJobs.GetJob(jobId, KqAccount));

    [HttpPost]
    [Route("batch-jobs/{jobId}/cancel")]
    [BsRequire("attendance:leave:batch", "attendance:adjust:batch", "attendance:makeup:batch", "attendance:overtime:batch", "attendance:makeupCard:batch", "attendance:supplement:batch")]
    public IHttpActionResult CancelBatchJob(long jobId) => Envelope(AttendanceExceptionJobs.CancelJob(jobId, KqAccount, CurrentUser));

    /* ==================== 辅助：解锁 / 元数据 / 编辑上下文 ==================== */

    [HttpPost]
    [Route("exceptions/{table}/{id}/unlock")]
    [BsRequire("attendance:exception:unlock")]
    public IHttpActionResult Unlock(string table, int id, AttUnlockRequest request) => Envelope(Exc.Unlock(table, id, request, CurrentUser));

    [HttpGet]
    [Route("exceptions/meta")]
    [BsRequire("attendance:leave:view", "attendance:adjust:view", "attendance:makeup:view", "attendance:overtime:view", "attendance:makeupCard:view", "attendance:supplement:view")]
    public IHttpActionResult Meta() => Envelope(AttendanceExceptionMeta.Meta(KqAccount, CurrentUser));

    [HttpGet]
    [Route("exceptions/context")]
    [BsRequire("attendance:leave:view", "attendance:adjust:view", "attendance:makeup:view", "attendance:overtime:view", "attendance:makeupCard:view", "attendance:supplement:view", "attendance:leave:create", "attendance:adjust:update", "attendance:makeup:create", "attendance:overtime:create", "attendance:makeupCard:create", "attendance:supplement:create")]
    public IHttpActionResult Context(int personId = 0, string date = null) => Envelope(AttendanceExceptionMeta.Context(KqAccount, personId, date));
}
}
