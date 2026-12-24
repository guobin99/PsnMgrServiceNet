using PsnMgr.Bs;
using System.Collections.Generic;

namespace PsnMgrService.Services.Attendance
{
    /* ---------- 账套 ---------- */
    public class AttAccountCreateRequest
    {
        public string? AccountCode { get; set; }
        public string? AccountName { get; set; }
        public string? DateBgn { get; set; }
        public string? Remark { get; set; }
    }

    public class AttCarryForwardRequest
    {
        public string? NewAccountCode { get; set; }
        public string? NewAccountName { get; set; }
        public string? DateEnd { get; set; }
        public string? NewDateBgn { get; set; }
        public string? Remark { get; set; }
        public bool ConfirmCsExited { get; set; }
        public int? ResumeFromStep { get; set; }
    }

    public class AttCarryInRequest
    {
        public bool ConfirmCsExited { get; set; }
        public int? ResumeFromStep { get; set; }
    }

    public class AttConfirmRequest
    {
        public string? ConfirmCode { get; set; }
        public bool Confirm { get; set; }
        public string? Reason { get; set; }
    }

    public class AttImportRequest
    {
        public List<int>? Ids { get; set; }
    }

    /* ---------- 考勤规则 ---------- */
    public class AttRuleItemRequest
    {
        public string? ParamCode { get; set; }
        public string? Value { get; set; }
    }

    public class AttRuleVersionRequest
    {
        public string? ParamCode { get; set; }
        public int ParamId { get; set; }
    }

    public class AttRuleSaveRequest
    {
        public List<AttRuleItemRequest>? Items { get; set; }
        public List<AttRuleVersionRequest>? Version { get; set; }
    }

    /* ---------- 假种 ---------- */
    public class AttLeaveTypeRequest
    {
        public string? KindNo { get; set; }
        public string? KindName { get; set; }
        public string? KindCode { get; set; }
        public bool? IsDeduct { get; set; }
        public bool? Enabled { get; set; }
        public int? SortNo { get; set; }
        public string? Remark { get; set; }
        public bool ConfirmNoMonthly { get; set; }
    }

    /* ---------- 法定假 ---------- */
    public class AttHolidayRequest
    {
        public string? HolidayDate { get; set; }
        public string? HolidayName { get; set; }
        public bool Confirm { get; set; }
    }

    public class AttHolidayImportRow
    {
        public string? HolidayDate { get; set; }
        public string? Date { get; set; }
        public string? HolidayName { get; set; }
        public string? Name { get; set; }

        /// <summary>支持 0/1、放假/上班、假日/调休等写法。</summary>
        public string? DayType { get; set; }
        public string? Type { get; set; }
    }

    public class AttHolidayImportRequest
    {
        public bool DryRun { get; set; }
        public bool? Replace { get; set; }
        public string? Mode { get; set; }
        public List<AttHolidayImportRow>? Rows { get; set; }
        public int? Source { get; set; }
        public string? ClientRequestId { get; set; }
    }

    /* ---------- 考勤机 ---------- */
    public class AttTerminalRequest
    {
        public string? MocName { get; set; }
        public int? MocType { get; set; }
        public int? KqMocType { get; set; }
        public int? IdentifyType { get; set; }
        public int? CommType { get; set; }
        public string? AreaNo { get; set; }
        public int? KqUseType { get; set; }
        public int? UseType { get; set; }
        public string? IpAddr { get; set; }
        public string? Addr485 { get; set; }
        public string? ComNo { get; set; }
        public string? Telphone { get; set; }
        public bool? UseKqServer { get; set; }
        public string? MocModel { get; set; }
        public string? MocSn { get; set; }
        public int? LimitDeal { get; set; }
        public string? Remark { get; set; }
    }

    /* ---------- 人员考勤信息 ---------- */
    public class AttPersonUpdateRequest
    {
        public string? ClassNo { get; set; }
        public int? WorktimeMode { get; set; }
        public int? OvertimeMode { get; set; }
        public int? RestMode { get; set; }
        public string? RestDays { get; set; }
        public bool? IsHolidayAsWorkTime { get; set; }
        public bool? IsOverTimeAsWorkTime { get; set; }
        public string? BsRemark { get; set; }
        public string? UpdateDate { get; set; }
    }

    public class AttPersonBatchRequest : AttPersonUpdateRequest
    {
        public List<int>? PersonIds { get; set; }
        public List<string>? Fields { get; set; }
    }

    public class AttPersonSyncRequest
    {
        public bool Confirm { get; set; }
        public string? Remark { get; set; }
    }

    /* ---------- 班次 ---------- */
    public class AttShiftSection
    {
        public int? Index { get; set; }
        public string? InTime { get; set; }
        public string? OutTime { get; set; }
        public int? Ahead { get; set; }
        public int? After { get; set; }
        public int? Deduct { get; set; }
        public int? InCard { get; set; }
        public int? OutCard { get; set; }
        public bool? Overtime { get; set; }
    }

    public class AttShiftSub
    {
        public int? IdKey { get; set; }
        public string? ShiftClassNo { get; set; }
        public string? ClassNo { get; set; }
        public int? ShiftDays { get; set; }
        public int? Days { get; set; }
        public string? WorktimeDate { get; set; }
        public string? DayClassNo { get; set; }
    }

    public class AttShiftSaveRequest
    {
        public string? ClassType { get; set; }
        public string? ClassName { get; set; }
        public int? ClassMark { get; set; }
        public string? Remark { get; set; }
        public string? StartDate { get; set; }
        public int? RuleMode { get; set; }
        public int? RuleCycle { get; set; }
        public List<AttShiftSection>? Sections { get; set; }
        public List<AttShiftSub>? Subs { get; set; }
        public string? UpdateDate { get; set; }
    }

    public class AttShiftPreviewRequest
    {
        public string? ClassNo { get; set; }
        public string? StartDate { get; set; }
        public int? Days { get; set; }
    }

    /* ---------- 排班 ---------- */
    public class AttAssignRequest
    {
        public string? ClassNo { get; set; }
        public List<int>? PersonIds { get; set; }
    }

    public class AttCalendarEntry
    {
        public string? WorktimeDate { get; set; }
        public string? Date { get; set; }
        public string? DayClassNo { get; set; }
        public string? ClassNo { get; set; }
    }

    public class AttCalendarRequest
    {
        public string? ClassNo { get; set; }
        public string? StartDate { get; set; }
        public List<AttCalendarEntry>? Entries { get; set; }
        public List<AttCalendarEntry>? Cells { get; set; }
        public bool? IsSaturdayOrSunday { get; set; }
        public bool Confirm { get; set; }
    }
}
