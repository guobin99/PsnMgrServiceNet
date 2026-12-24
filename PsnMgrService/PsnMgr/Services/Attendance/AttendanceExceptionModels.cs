using PsnMgr.Bs;
using System.Collections.Generic;

namespace PsnMgrService.Services.Attendance
{
    /* ---------- 异常处理公共 ---------- */
    public class AttUnlockRequest
    {
        public string? Reason { get; set; }
    }

    public class AttExceptionDeleteRequest
    {
        public bool Confirm { get; set; }
        public string? Reason { get; set; }
    }

    /* ---------- 请假登记 ---------- */
    public class AttLeaveRequest
    {
        public int PersonId { get; set; }
        public string? KindNo { get; set; }
        public string? LeaveDate { get; set; }
        public double? LeaveHour { get; set; }
        public bool? IsOutLeave { get; set; }
        public int? LeaveSect { get; set; }
        public string? Remark { get; set; }
        public string? LeaveTimeBgn { get; set; }
        public string? LeaveTimeEnd { get; set; }
        public bool SplitByDay { get; set; }
        public bool Force { get; set; }
    }

    public class AttLeaveBatchRequest
    {
        public string? DateBgn { get; set; }
        public string? DateEnd { get; set; }
        public List<int>? PersonIds { get; set; }
        public string? KindNo { get; set; }
        public double? LeaveHour { get; set; }
        public bool? IsOutLeave { get; set; }
        public int? LeaveSect { get; set; }
        public string? Remark { get; set; }
        public string? LeaveTimeBgn { get; set; }
        public string? LeaveTimeEnd { get; set; }
        public string? RequestHash { get; set; }
    }

    /* ---------- 班次调整 ---------- */
    public class AttClassAdjustRequest
    {
        public int PersonId { get; set; }
        public string? AdjustDate { get; set; }
        public string? ClassNo { get; set; }
        public string? Remark { get; set; }
    }

    public class AttClassAdjustCell
    {
        public int PersonId { get; set; }
        public string? Date { get; set; }
        public string? ClassNo { get; set; }
    }

    public class AttClassAdjustBatchRequest
    {
        public string? StartDate { get; set; }
        public List<AttClassAdjustCell>? Cells { get; set; }
        public List<int>? PersonIds { get; set; }
        public string? RequestHash { get; set; }
    }

    public class AttClassBatchDeleteRequest
    {
        public string? StartDate { get; set; }
        public List<int>? PersonIds { get; set; }
        public bool Confirm { get; set; }
    }

    /* ---------- 调休补班 ---------- */
    public class AttRestAdjustRequest
    {
        public int PersonId { get; set; }
        public string? AdjustDate { get; set; }
        public int? AdjustClass { get; set; }
        public double? AdjustHour { get; set; }
        public string? Remark { get; set; }
    }

    public class AttRestBatchRequest
    {
        public string? DateBgn { get; set; }
        public string? DateEnd { get; set; }
        public List<int>? PersonIds { get; set; }
        public int? AdjustClass { get; set; }
        public double? AdjustHour { get; set; }
        public bool SkipRestDays { get; set; }
        public string? Remark { get; set; }
        public string? RequestHash { get; set; }
    }

    /* ---------- 加班登记 ---------- */
    public class AttOvertimeRequest
    {
        public int PersonId { get; set; }
        public string? OverDate { get; set; }
        public double? OverHour { get; set; }
        public string? Remark { get; set; }
    }

    /* ---------- 增补刷卡 ---------- */
    public class AttSupplyRequest
    {
        public int PersonId { get; set; }
        public string? SupplyDate { get; set; }
        public string? SupplyTime { get; set; }
        public int? SupplyClass { get; set; }
        public string? SupplyReason { get; set; }
        public string? Remark { get; set; }
        public bool Force { get; set; }
    }

    /* ---------- 补出勤补加班 ---------- */
    public class AttFillRequest
    {
        public int PersonId { get; set; }
        public string? FillDate { get; set; }
        public int? FillClass { get; set; }
        public double? FillHour { get; set; }
        public string? Remark { get; set; }
    }

    /* ---------- 批量：加班登记 / 增补刷卡 / 补出勤补加班（按 kind 字段区分） ---------- */
    public class AttExtraBatchRequest
    {
        public string? DateBgn { get; set; }
        public string? DateEnd { get; set; }
        public List<int>? PersonIds { get; set; }
        public double? OverHour { get; set; }
        public string? SupplyTime { get; set; }
        public int? SupplyClass { get; set; }
        public string? SupplyReason { get; set; }
        public int? FillClass { get; set; }
        public double? FillHour { get; set; }
        public string? Remark { get; set; }
        public string? RequestHash { get; set; }
    }

    /* ---------- 申请审批 ---------- */
    public class AttApplyAuditRequest
    {
        public string? Remark { get; set; }
    }
}
