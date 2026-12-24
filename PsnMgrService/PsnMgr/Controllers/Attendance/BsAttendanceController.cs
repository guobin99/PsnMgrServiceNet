using System.Net;
using System.Net.Http;
using System.Web.Http;
using PsnMgr.Bs;
using PsnMgrService.Services.Attendance;

namespace PsnMgr.Controllers.Attendance
{
    /// <summary>
    /// 考勤管理-基础设置 RESTful 接口（8 模块 / 52 接口），.NET Framework Web API 2 版。
    /// 业务规则位于 Services/Attendance 共享层（与 NetCore 同一份源码），本控制器只做路由、鉴权与信封转换。
    /// </summary>
    [RoutePrefix("api/attendance")]
    public class BsAttendanceController : ApiController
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

    /* ==================== 1. 账套管理（9） ==================== */

    [HttpGet]
    [Route("accounts")]
    [BsRequire("attendance:account:view", "attendance:account:create", "attendance:account:carry", "attendance:account:delete", "attendance:account:export")]
    public IHttpActionResult Accounts() => Envelope(AttendanceAccounts.List(KqAccount));

    [HttpGet]
    [Route("accounts/{code}")]
    [BsRequire("attendance:account:view", "attendance:account:create", "attendance:account:carry", "attendance:account:delete", "attendance:account:export")]
    public IHttpActionResult AccountDetail(string code) => Envelope(AttendanceAccounts.Detail(code, KqAccount));

    [HttpPost]
    [Route("accounts")]
    [BsRequire("attendance:account:create")]
    public IHttpActionResult CreateAccount(AttAccountCreateRequest request) => Envelope(AttendanceAccounts.Create(request, CurrentUser));

    [HttpPost]
    [Route("accounts/{code}/carry-forward/preview")]
    [BsRequire("attendance:account:carry")]
    public IHttpActionResult CarryForwardPreview(string code, AttCarryForwardRequest request) => Envelope(AttendanceAccounts.CarryForwardPreview(code, request ?? new AttCarryForwardRequest()));

    [HttpPost]
    [Route("accounts/{code}/carry-forward")]
    [BsRequire("attendance:account:carry")]
    public IHttpActionResult CarryForward(string code, AttCarryForwardRequest request) => Envelope(AttendanceAccounts.CarryForward(code, request, CurrentUser));

    [HttpPost]
    [Route("accounts/{code}/carry-in/preview")]
    [BsRequire("attendance:account:carry")]
    public IHttpActionResult CarryInPreview(string code) => Envelope(AttendanceAccounts.CarryInPreview(code));

    [HttpPost]
    [Route("accounts/{code}/carry-in")]
    [BsRequire("attendance:account:carry")]
    public IHttpActionResult CarryIn(string code, AttCarryInRequest request) => Envelope(AttendanceAccounts.CarryIn(code, request, CurrentUser));

    [HttpDelete]
    [Route("accounts/{code}")]
    [BsRequire("attendance:account:delete")]
    public IHttpActionResult DeleteAccount(string code, AttConfirmRequest request) => Envelope(AttendanceAccounts.Delete(code, request, KqAccount, CurrentUser));

    [HttpGet]
    [Route("accounts/{code}/ops")]
    [BsRequire("attendance:account:view", "attendance:account:create", "attendance:account:carry", "attendance:account:delete", "attendance:account:export")]
    public IHttpActionResult AccountOps(string code, int page = 1, int pageSize = 20) => Envelope(AttendanceAccounts.Ops(code, page, pageSize));

    /* ==================== 2. 考勤规则（3） ==================== */

    [HttpGet]
    [Route("rules")]
    [BsRequire("attendance:rule:view", "attendance:rule:edit")]
    public IHttpActionResult Rules()
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceRules.GetRules());
    }

    [HttpGet]
    [Route("rules/meta")]
    [BsRequire("attendance:rule:view", "attendance:rule:edit")]
    public IHttpActionResult RulesMeta()
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceRules.GetMeta());
    }

    [HttpPut]
    [Route("rules")]
    [BsRequire("attendance:rule:edit")]
    public IHttpActionResult SaveRules(AttRuleSaveRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceRules.Save(request, CurrentUser));
    }

    /* ==================== 3. 假种定义（5） ==================== */

    [HttpGet]
    [Route("leave-types")]
    [BsRequire("attendance:leaveType:view", "attendance:leaveType:create", "attendance:leaveType:update", "attendance:leaveType:delete")]
    public IHttpActionResult LeaveTypes(string keyword = null, bool? enabled = null, int page = 1, int pageSize = 20)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceLeaveTypes.List(keyword, enabled, page, pageSize));
    }

    [HttpPost]
    [Route("leave-types")]
    [BsRequire("attendance:leaveType:create")]
    public IHttpActionResult CreateLeaveType(AttLeaveTypeRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceLeaveTypes.Create(request, CurrentUser));
    }

    [HttpPut]
    [Route("leave-types/{kindNo}")]
    [BsRequire("attendance:leaveType:update")]
    public IHttpActionResult UpdateLeaveType(string kindNo, AttLeaveTypeRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceLeaveTypes.Update(kindNo, request, CurrentUser));
    }

    [HttpDelete]
    [Route("leave-types/{kindNo}")]
    [BsRequire("attendance:leaveType:delete")]
    public IHttpActionResult DeleteLeaveType(string kindNo)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceLeaveTypes.Delete(kindNo, CurrentUser));
    }

    [HttpGet]
    [Route("leave-types/{kindNo}/usage")]
    [BsRequire("attendance:leaveType:view", "attendance:leaveType:create", "attendance:leaveType:update", "attendance:leaveType:delete")]
    public IHttpActionResult LeaveTypeUsage(string kindNo)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceLeaveTypes.Usage(kindNo));
    }

    /* ==================== 4. 法定假定义（6） ==================== */

    [HttpGet]
    [Route("holidays")]
    [BsRequire("attendance:holiday:view", "attendance:holiday:create", "attendance:holiday:update", "attendance:holiday:delete", "attendance:holiday:import")]
    public IHttpActionResult HolidaysCyclic()
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceHolidays.ListCyclic());
    }

    [HttpPost]
    [Route("holidays")]
    [BsRequire("attendance:holiday:create")]
    public IHttpActionResult CreateHoliday(AttHolidayRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceHolidays.CreateCyclic(request, CurrentUser));
    }

    [HttpPut]
    [Route("holidays/{date}")]
    [BsRequire("attendance:holiday:update")]
    public IHttpActionResult UpdateHoliday(string date, AttHolidayRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceHolidays.UpdateCyclic(date, request, CurrentUser));
    }

    [HttpDelete]
    [Route("holidays/{date}")]
    [BsRequire("attendance:holiday:delete")]
    public IHttpActionResult DeleteHoliday(string date, AttConfirmRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceHolidays.DeleteCyclic(date, request, CurrentUser));
    }

    [HttpGet]
    [Route("holidays/{year}")]
    [BsRequire("attendance:holiday:view", "attendance:holiday:create", "attendance:holiday:update", "attendance:holiday:delete", "attendance:holiday:import")]
    public IHttpActionResult HolidayYear(int year)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceHolidays.GetYear(year));
    }

    [HttpPost]
    [Route("holidays/{year}/import")]
    [BsRequire("attendance:holiday:import", "attendance:holiday:create", "attendance:holiday:update")]
    public IHttpActionResult ImportHolidayYear(int year, AttHolidayImportRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceHolidays.ImportYear(year, request, CurrentUser));
    }

    /* ==================== 5. 考勤机设置（6） ==================== */

    [HttpGet]
    [Route("terminals")]
    [BsRequire("attendance:terminal:view", "attendance:terminal:create", "attendance:terminal:update", "attendance:terminal:delete", "attendance:terminal:test")]
    public IHttpActionResult Terminals(string keyword = null, int? mocType = null, int page = 1, int pageSize = 20)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceTerminals.List(keyword, mocType, page, pageSize));
    }

    [HttpPost]
    [Route("terminals")]
    [BsRequire("attendance:terminal:create")]
    public IHttpActionResult CreateTerminal(AttTerminalRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceTerminals.Create(request, CurrentUser));
    }

    [HttpPut]
    [Route("terminals/{mocNo}")]
    [BsRequire("attendance:terminal:update")]
    public IHttpActionResult UpdateTerminal(string mocNo, AttTerminalRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceTerminals.Update(mocNo, request, CurrentUser));
    }

    [HttpDelete]
    [Route("terminals/{mocNo}")]
    [BsRequire("attendance:terminal:delete")]
    public IHttpActionResult DeleteTerminal(string mocNo)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceTerminals.Delete(mocNo, CurrentUser));
    }

    [HttpPost]
    [Route("terminals/{mocNo}/test")]
    [BsRequire("attendance:terminal:test")]
    public IHttpActionResult TestTerminal(string mocNo)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceTerminals.Test(mocNo, CurrentUser));
    }

    [HttpGet]
    [Route("terminals/{mocNo}/usage")]
    [BsRequire("attendance:terminal:view", "attendance:terminal:create", "attendance:terminal:update", "attendance:terminal:delete", "attendance:terminal:test")]
    public IHttpActionResult TerminalUsage(string mocNo)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceTerminals.Usage(mocNo));
    }

    /* ==================== 6. 人员考勤信息（6） ==================== */

    [HttpGet]
    [Route("persons")]
    [BsRequire("attendance:person:view", "attendance:person:update", "attendance:person:batch", "attendance:person:sync")]
    public IHttpActionResult Persons(int? deptId = null, string keyword = null, string classNo = null,
        int? state = null, bool? unassigned = null, bool includeDisabled = false,
        int page = 1, int pageSize = 20)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendancePersons.List(deptId, keyword, classNo, state, unassigned, includeDisabled, page, pageSize, CurrentUser));
    }

    [HttpGet]
    [Route("persons/sync/status")]
    [BsRequire("attendance:person:view", "attendance:person:update", "attendance:person:batch", "attendance:person:sync")]
    public IHttpActionResult PersonSyncStatus()
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendancePersons.SyncStatus());
    }

    [HttpPut]
    [Route("persons/{personId}")]
    [BsRequire("attendance:person:update")]
    public IHttpActionResult UpdatePerson(int personId, AttPersonUpdateRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendancePersons.Update(personId, request, CurrentUser));
    }

    [HttpPost]
    [Route("persons/batch-update")]
    [BsRequire("attendance:person:batch")]
    public IHttpActionResult BatchUpdatePersons(AttPersonBatchRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendancePersons.BatchUpdate(request, CurrentUser));
    }

    [HttpPost]
    [Route("persons/sync")]
    [BsRequire("attendance:person:sync")]
    public IHttpActionResult SyncPersons(AttPersonSyncRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendancePersons.Sync(request ?? new AttPersonSyncRequest(), CurrentUser));
    }

    [HttpGet]
    [Route("persons/{personId}/logs")]
    [BsRequire("attendance:person:view", "attendance:person:update", "attendance:person:batch", "attendance:person:sync")]
    public IHttpActionResult PersonLogs(int personId, string from = null, string to = null, int page = 1, int pageSize = 20)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendancePersons.Logs(personId, from, to, page, pageSize));
    }

    /* ==================== 7. 班次设置（9） ==================== */

    [HttpGet]
    [Route("shifts")]
    [BsRequire("attendance:shift:view", "attendance:shift:create", "attendance:shift:update", "attendance:shift:delete", "attendance:shift:preview")]
    public IHttpActionResult Shifts(string type = null, string keyword = null)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.List(type, keyword));
    }

    [HttpPost]
    [Route("shifts/preview")]
    [BsRequire("attendance:shift:preview", "attendance:shift:view")]
    public IHttpActionResult PreviewShift(AttShiftPreviewRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.Preview(request));
    }

    [HttpGet]
    [Route("shifts/{classNo}")]
    [BsRequire("attendance:shift:view", "attendance:shift:create", "attendance:shift:update", "attendance:shift:delete", "attendance:shift:preview")]
    public IHttpActionResult ShiftDetail(string classNo)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.Detail(classNo));
    }

    [HttpPost]
    [Route("shifts")]
    [BsRequire("attendance:shift:create")]
    public IHttpActionResult CreateShift(AttShiftSaveRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.Create(request, CurrentUser));
    }

    [HttpPut]
    [Route("shifts/{classNo}")]
    [BsRequire("attendance:shift:update")]
    public IHttpActionResult UpdateShift(string classNo, AttShiftSaveRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.Update(classNo, request, CurrentUser));
    }

    [HttpDelete]
    [Route("shifts/{classNo}")]
    [BsRequire("attendance:shift:delete")]
    public IHttpActionResult DeleteShift(string classNo, AttConfirmRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.Delete(classNo, request, CurrentUser));
    }

    [HttpPost]
    [Route("shifts/{classNo}/sub")]
    [BsRequire("attendance:shift:update")]
    public IHttpActionResult AddShiftSubs(string classNo, AttShiftSaveRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.AddSubs(classNo, request, CurrentUser));
    }

    [HttpPut]
    [Route("shifts/{classNo}/sub/{idKey}")]
    [BsRequire("attendance:shift:update")]
    public IHttpActionResult UpdateShiftSub(string classNo, int idKey, AttShiftSaveRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.UpdateSub(classNo, idKey, request, CurrentUser));
    }

    [HttpDelete]
    [Route("shifts/{classNo}/sub/{idKey}")]
    [BsRequire("attendance:shift:update")]
    public IHttpActionResult DeleteShiftSub(string classNo, int idKey)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceShifts.DeleteSub(classNo, idKey, CurrentUser));
    }

    /* ==================== 8. 安排班次（8） ==================== */

    [HttpGet]
    [Route("schedules")]
    [BsRequire("attendance:schedule:view", "attendance:schedule:assign", "attendance:schedule:batch", "attendance:schedule:cancel")]
    public IHttpActionResult Schedules(string classNo = null, string keyword = null, int page = 1, int pageSize = 20)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.ListAssigned(classNo ?? string.Empty, page, pageSize, keyword, CurrentUser));
    }

    [HttpPost]
    [Route("schedules/assign/preview")]
    [BsRequire("attendance:schedule:assign", "attendance:schedule:view")]
    public IHttpActionResult AssignPreview(AttAssignRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.AssignPreview(request, CurrentUser));
    }

    [HttpPost]
    [Route("schedules/assign")]
    [BsRequire("attendance:schedule:assign")]
    public IHttpActionResult Assign(AttAssignRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out var ctx);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.Assign(request, ctx.AccountCode, CurrentUser));
    }

    [HttpGet]
    [Route("schedules/calendar")]
    [BsRequire("attendance:schedule:view", "attendance:schedule:assign", "attendance:schedule:batch", "attendance:schedule:cancel")]
    public IHttpActionResult Calendar(string classNo = null, string startDate = null)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out _);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.Calendar(classNo ?? string.Empty, startDate));
    }

    [HttpPost]
    [Route("schedules/calendar/preview")]
    [BsRequire("attendance:schedule:batch", "attendance:schedule:view", "attendance:schedule:assign")]
    public IHttpActionResult CalendarPreview(AttCalendarRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out var ctx);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.CalendarPreview(request, ctx.AccountCode, CurrentUser));
    }

    [HttpPost]
    [Route("schedules/calendar")]
    [BsRequire("attendance:schedule:batch")]
    public IHttpActionResult SaveCalendar(AttCalendarRequest request)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out var ctx);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.SaveCalendar(request, ctx.AccountCode, CurrentUser));
    }

    [HttpGet]
    [Route("schedules/jobs/{jobId}")]
    [BsRequire("attendance:schedule:view", "attendance:schedule:assign", "attendance:schedule:batch", "attendance:schedule:cancel")]
    public IHttpActionResult ScheduleJob(long jobId)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, false, out var ctx);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.GetJob(jobId, ctx.AccountCode));
    }

    [HttpPost]
    [Route("schedules/jobs/{jobId}/cancel")]
    [BsRequire("attendance:schedule:cancel")]
    public IHttpActionResult CancelScheduleJob(long jobId)
    {
        using var db = SqlAccess.Open();
        var fail = Att.RequireAccount(db, KqAccount, true, out var ctx);
        return fail != null ? Envelope(fail) : Envelope(AttendanceSchedules.CancelJob(jobId, ctx.AccountCode, CurrentUser));
    }
}
}
