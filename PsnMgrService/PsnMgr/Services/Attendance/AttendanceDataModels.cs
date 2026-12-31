using PsnMgr.Bs;
using System;
using System.Collections.Generic;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>整理（按日重建）请求：确认时须 confirm=true，并可回传预览令牌。</summary>
    public class KqDealRequest
    {
        public string DateBgn { get; set; }
        public string DateEnd { get; set; }
        public bool Confirm { get; set; }
        public string PreviewToken { get; set; }
    }

    /// <summary>每日考勤重算请求；bAudit 由服务端读取 KQ_SysParam.Is_Auditing，忽略前端传值。</summary>
    public class KqCalcRequest
    {
        public string DateBgn { get; set; }
        public string DateEnd { get; set; }
        public int? DeptId { get; set; }
        public List<int> DeptIds { get; set; }
        public List<int> PersonIds { get; set; }
        public bool Confirm { get; set; }
        public string PreviewToken { get; set; }
    }

    /// <summary>通用查询/导出筛选请求（用于 POST export / snapshot 等）。</summary>
    public class KqFilterRequest
    {
        public string DateBgn { get; set; }
        public string DateEnd { get; set; }
        public string Month { get; set; }
        public int? DeptId { get; set; }
        public List<int> DeptIds { get; set; }
        public int? PersonId { get; set; }
        public List<int> PersonIds { get; set; }
        public string CardNo { get; set; }
        public string Keyword { get; set; }
        public string MocNo { get; set; }
        public string DataFlags { get; set; }
        public string FlagGroup { get; set; }
        public string ClassNo { get; set; }
        public string ExceptionType { get; set; }
        public bool OnlyAbnormal { get; set; }
        public bool OnlyIncomplete { get; set; }
        public bool OnlyUncalculated { get; set; }
        public bool? IncludeDisabled { get; set; }
        public bool IncludeUnprocessed { get; set; }
        public bool ConfirmLargeRange { get; set; }
        public List<string> Accounts { get; set; }
        public List<string> Columns { get; set; }
        public string Format { get; set; }
        public string ExportMode { get; set; }
    }

    /// <summary>生物识别下发/回读/删除请求。</summary>
    public class KqBioSyncRequest
    {
        public string MocNo { get; set; }
        public List<string> MocNos { get; set; }
        public List<int> PersonIds { get; set; }
        /// <summary>按人员编号批量操作（注销生物识别信息、修改终端机权限等），与 PersonIds 二选一。</summary>
        public List<string> PersonNos { get; set; }
        /// <summary>终端机权限：0 用户、1 管理员、2 登记员。</summary>
        public int? UserType { get; set; }
        /// <summary>名单下传日志重试的日志 ID 列表。</summary>
        public List<long> LogIds { get; set; }
        public int? DeptId { get; set; }
        public List<int> DeptIds { get; set; }
        /// <summary>显式声明下发范围＝全部在册人员（不含离职，除非另传 IncludeLeft）。为防误全库下发，未传人员/部门且未置此标记时不做全量解析。</summary>
        public bool AllPersons { get; set; }
        public bool OnlyMissing { get; set; }
        /// <summary>下发内容：person（人员/名单）、card（卡号）、template（模板）、all（全部，默认）。</summary>
        public string Content { get; set; }
        public int? OpType { get; set; }
        public bool IncludeLeft { get; set; }
        public string DateBgn { get; set; }
        public string DateEnd { get; set; }
        public bool Confirm { get; set; }
        public string ConfirmToken { get; set; }
        public string ConfirmNo { get; set; }
        public long? RetryFromLogId { get; set; }
        /// <summary>增量下发（PushList mode=2），仅对上传员工信息有效。</summary>
        public bool Increment { get; set; }
        /// <summary>单台清空时的确认机号。</summary>
        public string ConfirmText { get; set; }
        /// <summary>清空终端人员时逐台确认文本（键为机号，值须与该机号一致）。</summary>
        public Dictionary<string, string> ConfirmTextMap { get; set; }
    }

    public class KqImportBody
    {
        public string Content { get; set; }
        public string FileName { get; set; }
        public bool Preview { get; set; }
        public string FormatConfig { get; set; }
    }

    /// <summary>从查询字符串键值构建 KqFilterRequest（兼容逗号分隔或重复键）。</summary>
    public static class KqFilterBinder
    {
        private static string FirstNonEmpty(Func<string, string> get, params string[] keys)
        {
            foreach (var k in keys)
            {
                var v = get(k);
                if (!string.IsNullOrWhiteSpace(v)) return v;
            }
            return null;
        }

        public static KqFilterRequest Bind(Func<string, string> get)
        {
            var f = new KqFilterRequest();
            if (get == null) return f;
            f.DateBgn = FirstNonEmpty(get, "dateBgn", "dateFrom", "startDate");
            f.DateEnd = FirstNonEmpty(get, "dateEnd", "dateTo", "endDate");
            f.Month = get("month");
            var did = get("deptId"); if (int.TryParse(did, out var di) && di > 0) f.DeptId = di;
            var dids = FirstNonEmpty(get, "deptIds"); if (!string.IsNullOrWhiteSpace(dids)) f.DeptIds = KqCommon.ParseIntList(dids);
            var pid = get("personId"); if (int.TryParse(pid, out var pi) && pi > 0) f.PersonId = pi;
            var pids = FirstNonEmpty(get, "personIds"); if (!string.IsNullOrWhiteSpace(pids)) f.PersonIds = KqCommon.ParseIntList(pids);
            f.CardNo = get("cardNo");
            f.Keyword = FirstNonEmpty(get, "keyword", "search");
            f.MocNo = get("mocNo");
            f.DataFlags = FirstNonEmpty(get, "dataFlags", "flag");
            f.FlagGroup = FirstNonEmpty(get, "flagGroup", "group");
            f.ClassNo = get("classNo");
            f.ExceptionType = FirstNonEmpty(get, "exceptionType", "abnormalType");
            f.OnlyAbnormal = IsTrue(get("onlyAbnormal"));
            f.OnlyIncomplete = IsTrue(get("onlyIncomplete"));
            f.OnlyUncalculated = IsTrue(get("onlyUncalculated"));
            var inc = get("includeDisabled"); if (!string.IsNullOrWhiteSpace(inc)) f.IncludeDisabled = IsTrue(inc);
            f.IncludeUnprocessed = IsTrue(get("includeUnprocessed"));
            f.ConfirmLargeRange = IsTrue(get("confirmLargeRange"));
            var acc = FirstNonEmpty(get, "accounts", "accountCodes");
            if (acc != null) f.Accounts = KqCommon.ParseStrList(acc);
            var cols = FirstNonEmpty(get, "columns"); if (!string.IsNullOrWhiteSpace(cols)) f.Columns = KqCommon.ParseStrList(cols);
            f.Format = get("format");
            f.ExportMode = get("exportMode");
            return f;
        }

        private static bool IsTrue(string v)
        {
            return v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        }
    }
}
