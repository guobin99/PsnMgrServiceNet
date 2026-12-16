using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Consume
    {


    /// <summary>
    /// 消费流水（文档第四章，菜单 900221）。全程只读：查询、明细、留痕、导出，
    /// 任何更正都走纠错（第五章）或冲正（第八章），因此本控制器不出现 UPDATE/INSERT 业务表。
    /// </summary>
    [RoutePrefix("api/consume/records")]
    public class ConsumeRecordsController : BsConsumeControllerBase
    {
        private const int MaxSpanDays = 366;
        private const int MaxExportRows = 200000;

        private static string CurrentUser { get { return BsIdentity.CurrentUserNo(); } }

        /// <summary>GET api/consume/records：分页查询。默认按 Consume_Time 过滤（文档 4.3）。</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("consume:record:view")]
        public IHttpActionResult List([FromUri] ConsumeRecordQuery query)
        {
            var db = SqlAccess.Open();
            try
            {
                var error = BuildWhere(db, query, out var where, out var parameters, out var order);
                if (error != null) return error;

                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_Consume c LEFT JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID" + where, parameters.ToArray());
                var pageSize = ConsumeBiz.ClampPageSize(query.pageSize);
                var page = ConsumeBiz.ClampPage(query.page);

                // SQL Server 2008 R2 不支持 OFFSET/FETCH，改用 ROW_NUMBER 派生表分页；排序用内层别名（兼容级别 90）
                var rows = db.Query<ConsumeFlowRow>(
                    "SELECT * FROM (SELECT q.*, ROW_NUMBER() OVER (ORDER BY q.consumeTime DESC, q.idKey DESC) AS __rn FROM (" +
                    ConsumeFlow.SelectSql + where + @") q) t WHERE t.__rn BETWEEN @skip + 1 AND @skip + @take",
                    parameters.Concat(new[]
                    {
                        SqlSession.P("@skip", (page - 1) * pageSize),
                        SqlSession.P("@take", pageSize),
                    }).ToArray());

                var summary = Sum(db, where, parameters);
                return BsApi.Ok(new { total, page, pageSize, items = rows, summary });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>GET api/consume/records/summary：汇总条（笔数、正数合计、负数合计、净额）。</summary>
        [HttpGet]
        [Route("summary")]
        [BsRequire("consume:record:view")]
        public IHttpActionResult Summary([FromUri] ConsumeRecordQuery query)
        {
            var db = SqlAccess.Open();
            try
            {
                var error = BuildWhere(db, query, out var where, out var parameters, out _);
                if (error != null) return error;
                return BsApi.Ok(Sum(db, where, parameters));
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>GET api/consume/records/{idKey}：单条详情，含三个余额与是否可纠错。</summary>
        [HttpGet]
        [Route("{idKey:long}")]
        [BsRequire("consume:record:view")]
        public IHttpActionResult Detail(long idKey)
        {
            var db = SqlAccess.Open();
            try
            {
                var row = db.QuerySingle<ConsumeFlowRow>(ConsumeFlow.SelectSql + " WHERE c.ID_KEY = @id", SqlSession.P("@id", idKey));
                if (row == null) return BsApi.NotFound("流水不存在或已被归档");

                var settleDate = ConsumeBiz.SettleDate(db);
                var canCorrect = row.dataType != 3 && row.bizType != 4 && !ConsumeBiz.IsSettled(settleDate, row.consumeTime);
                var reason = row.dataType == 3 ? "该笔已是软件纠错记录"
                    : row.bizType == 4 ? "该笔已冲正"
                    : ConsumeBiz.IsSettled(settleDate, row.consumeTime) ? "该笔已结算，请走冲正" : null;

                return BsApi.Ok(new
                {
                    row,
                    canCorrect,
                    blockReason = reason,
                    settleDate,
                    details = ConsumeFlow.Details(db, idKey),
                    cardNo = ConsumeBiz.MaskCardNo(db.Scalar(@"SELECT p.Card_No FROM dbo.XF_Consume c LEFT JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID WHERE c.ID_KEY = @id", SqlSession.P("@id", idKey)) as string),
                });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>GET api/consume/records/{idKey}/details：菜品明细。</summary>
        [HttpGet]
        [Route("{idKey:long}/details")]
        [BsRequire("consume:record:view")]
        public IHttpActionResult Details(long idKey)
        {
            var db = SqlAccess.Open();
            try
            {
                return BsApi.Ok(new { items = ConsumeFlow.Details(db, idKey) });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>GET api/consume/records/{idKey}/traces：留痕链（终端原生流水无人工操作）。</summary>
        [HttpGet]
        [Route("{idKey:long}/traces")]
        [BsRequire("consume:record:view")]
        public IHttpActionResult Traces(long idKey)
        {
            var db = SqlAccess.Open();
            try
            {
                var items = db.Query<ConsumeTraceRow>(@"
    SELECT Log_ID AS logId, Trace_ID AS traceId, Op_Type AS opType, Target_Table AS targetTable, Target_ID AS targetId,
           Before_Json AS beforeJson, After_Json AS afterJson, Fund_Delta AS fundDelta, Balance_After AS balanceAfter,
           Result AS result, Error_Code AS errorCode, Error_Msg AS errorMsg, Operator AS operatorNo, Op_Time AS opTime, Remark AS remark
      FROM dbo.BS_BizOpLog
     WHERE (Target_Table = 'XF_Consume' AND Target_ID = @id)
        OR After_Json LIKE @newId
     ORDER BY Log_ID",
                    SqlSession.P("@id", idKey),
                    SqlSession.P("@newId", "%\"newId\":" + idKey.ToString(CultureInfo.InvariantCulture) + "%"));

                return BsApi.Ok(new { items, empty = items.Count == 0 });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>
        /// POST api/consume/records/export：导出查询结果（文档 4.5）。
        /// 采用同步流式导出而非异步任务：本册上限 20 万行，超过即拒绝并提示缩小时间范围；
        /// 导出动作本身写留痕（Op_Type=9）。
        /// </summary>
        [HttpPost]
        [Route("export")]
        [BsRequire("consume:record:export")]
        public IHttpActionResult Export(ConsumeRecordQuery query)
        {
            var db = SqlAccess.Open();
            try
            {
                query.page = 1;
                var error = BuildWhere(db, query, out var where, out var parameters, out var order);
                if (error != null) return error;

                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_Consume c LEFT JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID" + where, parameters.ToArray());
                if (total > MaxExportRows)
                    return BsApi.BadRequest($"结果 {total} 行，超过单次导出上限 {MaxExportRows} 行，请缩小时间范围");

                var rows = db.Query<ConsumeFlowRow>(ConsumeFlow.SelectSql + where + order, parameters.ToArray());
                var modeLabels = BsConsumeModeCatalog.Load(db).ToDictionary(item => item.value, item => item.label);

                var csv = new StringBuilder();
                csv.AppendLine("流水号,人员编号,姓名,部门,消费时间,消费模式,金额,份数,时长,用量,餐别,商品,机号,终端流水号,卡余额,库余额,小账户,类型,业务来源,上传时间,操作人");
                foreach (var row in rows)
                {
                    var modeText = modeLabels.ContainsKey(row.consumeMode) ? modeLabels[row.consumeMode] : ConsumeModeText(row.consumeMode);
                    csv.AppendLine(string.Join(",",
                        row.idKey.ToString(CultureInfo.InvariantCulture),
                        Csv(row.personNo), Csv(row.personName), Csv(row.deptName),
                        row.consumeTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                        modeText,
                        row.consumeFund.ToString("0.00", CultureInfo.InvariantCulture),
                        (row.consumeCopy ?? 0).ToString(CultureInfo.InvariantCulture),
                        (row.consumeTimeLen ?? 0).ToString("0.##", CultureInfo.InvariantCulture),
                        (row.consumeCapacity ?? 0).ToString("0.##", CultureInfo.InvariantCulture),
                        Csv(row.repastName), Csv(row.wareName), Csv(row.mocNo), Csv(row.comNo),
                        row.cardBalance.ToString("0.00", CultureInfo.InvariantCulture),
                        (row.dbBalance ?? 0).ToString("0.00", CultureInfo.InvariantCulture),
                        (row.smallAccount ?? 0).ToString("0.00", CultureInfo.InvariantCulture),
                        DataTypeText(row.dataType), BizTypeText(row.bizType),
                        row.downloadTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty,
                        Csv(row.opUser)));
                }

                var traceId = ConsumeBiz.TraceId();
                ConsumeBizLog.Write(db, traceId, ConsumeBizLog.OpExport, "XF_Consume", null,
                    before: new { from = query.beginTime, to = query.endTime, person = query.keyword, mocNo = query.mocNo },
                    after: new { rows = rows.Count }, operatorNo: CurrentUser, remark: "导出消费流水");

                var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
                var fileName = "消费流水_" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".csv";
                return ResponseMessage(BsConsumeFile.Content(bytes, "text/csv", fileName));
            }
            finally
            {
                db.Dispose();
            }
        }

        /* ---------------- 内部实现 ---------------- */

        private static string Csv(string value)
        {
            var text = (value ?? string.Empty).Replace("\"", "\"\"");
            return text.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + text + "\"" : text;
        }

        /// <summary>消费模式文案：与系统参数 MODE_SF 一致（0记次/1记份/2键值/3金额/4菜谱/5时长/6自定义单价/255餐别模式）。</summary>
        private static string ConsumeModeText(int mode)
        {
            switch (mode)
            {
                case 0: return "记次";
                case 1: return "记份";
                case 2: return "键值";
                case 3: return "金额";
                case 4: return "菜谱";
                case 5: return "时长";
                case 6: return "自定义单价";
                case 255: return "餐别模式";
                default: return "模式" + mode;
            }
        }

        /// <summary>
        /// Data_Type 标签按 CS 权威语义展示（uSession.pas / uCorrectConsume.pas / uSFConsumeRpt.pas）：
        /// 0正常消费 / 1手工补消费 / 2硬件纠错 / 3软件纠错 / 4纠错后消费 / 5假写卡 / 7未结算时长。
        /// BS_Biz_Type 单独表示 BS 侧业务来源，不与 Data_Type 混用。
        /// </summary>
        private static string DataTypeText(int dataType)
        {
            switch (dataType)
            {
                case 0: return "正常消费";
                case 1: return "手工补消费";
                case 2: return "硬件纠错";
                case 3: return "软件纠错";
                case 4: return "纠错后消费";
                case 5: return "假写卡";
                case 7: return "未结算时长";
                default: return "类型" + dataType;
            }
        }

        private static string BizTypeText(int? bizType)
        {
            switch (bizType)
            {
                case 1: return "纠错冲销";
                case 2: return "补录";
                case 3: return "导入";
                case 4: return "冲正";
                default: return "终端写入";
            }
        }

        /// <summary>
        /// 组装过滤条件。校验顺序固定为"时间 → 金额 → 卡号 → 分页"，两套后端必须一致，
        /// 否则同一请求在两套服务上会返回不同错误码（文档 14.2）。
        /// </summary>
        private IHttpActionResult BuildWhere(SqlSession db, ConsumeRecordQuery query,
            out string where, out List<System.Data.SqlClient.SqlParameter> parameters, out string order)
        {
            where = " WHERE 1 = 1";
            parameters = new List<System.Data.SqlClient.SqlParameter>();
            order = " ORDER BY c.Consume_Time DESC, c.ID_KEY DESC";

            var begin = query.beginTime ?? DateTime.Today;
            var end = query.endTime ?? DateTime.Now;
            if (begin > end) return BsApi.BadRequest("起始时间不能晚于结束时间");
            if ((end.Date - begin.Date).TotalDays > MaxSpanDays)
                return BsApi.BadRequest($"时间跨度不得超过 {MaxSpanDays} 天，请缩小范围");

            // 文档 V0401：默认按消费时间；只有在排查上传延迟时才切到上传时间
            var column = string.Equals(query.timeMode, "download", StringComparison.OrdinalIgnoreCase)
                ? "c.Download_Time" : "c.Consume_Time";
            // 结束日期只给了日子时补到当天 23:59:59，否则会把当天下午的流水漏掉
            var endValue = end.TimeOfDay == TimeSpan.Zero ? end.Date.AddDays(1).AddSeconds(-1) : end;
            where += " AND " + column + " >= @begin AND " + column + " <= @end";
            parameters.Add(SqlSession.P("@begin", begin));
            parameters.Add(SqlSession.P("@end", endValue));

            if (query.fundFrom.HasValue || query.fundTo.HasValue)
            {
                var from = query.fundFrom ?? 0m;
                var to = query.fundTo ?? decimal.MaxValue;
                if (from < 0 || to < 0) return BsApi.BadRequest("金额区间两端必须为非负数");
                if (from > to) return BsApi.BadRequest("金额下限不能大于上限");
                where += " AND c.Consume_Fund >= @fundFrom AND c.Consume_Fund <= @fundTo";
                parameters.Add(SqlSession.P("@fundFrom", from));
                parameters.Add(SqlSession.P("@fundTo", to));
            }

            var keyword = ConsumeBiz.Trim(query.keyword);
            if (keyword.Length > 0)
            {
                // 工号/姓名走模糊；纯数字且长度 ≥4 时同时按卡号匹配（V0405 防全表扫描）
                where += " AND (p.Person_No LIKE @key OR p.Person_Name LIKE @key";
                parameters.Add(SqlSession.P("@key", "%" + keyword + "%"));
                if (keyword.Length >= 4 && keyword.All(char.IsDigit))
                {
                    where += " OR p.Card_No = @cardNo";
                    parameters.Add(SqlSession.P("@cardNo", keyword));
                }
                where += ")";
            }

            if (!string.IsNullOrWhiteSpace(query.personNo))
            {
                where += " AND p.Person_No = @personNo";
                parameters.Add(SqlSession.P("@personNo", ConsumeBiz.Trim(query.personNo)));
            }
            if (query.personId.HasValue)
            {
                where += " AND c.Person_ID = @personId";
                parameters.Add(SqlSession.P("@personId", query.personId.Value));
            }
            if (!string.IsNullOrWhiteSpace(query.mocNo))
            {
                where += " AND c.MOC_No = @mocNo";
                parameters.Add(SqlSession.P("@mocNo", ConsumeBiz.Trim(query.mocNo)));
            }
            if (!string.IsNullOrEmpty(query.repastNo))
            {
                where += " AND c.Repast_No = @repastNo";
                parameters.Add(SqlSession.P("@repastNo", ConsumeBiz.Trim(query.repastNo)));
            }
            if (query.wareId.HasValue)
            {
                where += " AND c.Ware_ID = @wareId";
                parameters.Add(SqlSession.P("@wareId", query.wareId.Value));
            }
            if (query.consumeMode.HasValue)
            {
                where += " AND c.Consume_Mode = @mode";
                parameters.Add(SqlSession.P("@mode", query.consumeMode.Value));
            }
            if (query.dataType.HasValue)
            {
                where += " AND ISNULL(c.Data_Type, 0) = @dataType";
                parameters.Add(SqlSession.P("@dataType", query.dataType.Value));
            }
            if (query.bizType.HasValue)
            {
                where += " AND ISNULL(c.BS_Biz_Type, 0) = @bizType";
                parameters.Add(SqlSession.P("@bizType", query.bizType.Value));
            }
            if (!string.IsNullOrWhiteSpace(query.opUser))
            {
                where += " AND c.BS_Op_User = @opUser";
                parameters.Add(SqlSession.P("@opUser", ConsumeBiz.Trim(query.opUser)));
            }
            if (!string.IsNullOrWhiteSpace(query.systemNo))
            {
                where += " AND c.System_No = @systemNo";
                parameters.Add(SqlSession.P("@systemNo", ConsumeBiz.Trim(query.systemNo)));
            }
            // 部门（含下级）：用 EXISTS 子查询，避免 COUNT/Sum 未 join ST_Department 时报错
            if (!string.IsNullOrWhiteSpace(query.deptNo))
            {
                where += " AND EXISTS (SELECT 1 FROM dbo.ST_Person sp LEFT JOIN dbo.ST_Department sd ON sd.Dept_ID = sp.Dept_ID" +
                         " WHERE sp.Person_ID = c.Person_ID AND sd.Dept_No LIKE @deptLike)";
                parameters.Add(SqlSession.P("@deptLike", ConsumeBiz.Trim(query.deptNo) + "%"));
            }
            return null;
        }

        private static object Sum(SqlSession db, string where, List<System.Data.SqlClient.SqlParameter> parameters)
        {
            var row = db.QuerySingleRow(@"
    SELECT COUNT(1) AS total,
           ISNULL(SUM(CASE WHEN c.Consume_Fund > 0 THEN c.Consume_Fund ELSE 0 END), 0) AS positiveFund,
           ISNULL(SUM(CASE WHEN c.Consume_Fund < 0 THEN c.Consume_Fund ELSE 0 END), 0) AS negativeFund,
           ISNULL(SUM(c.Consume_Fund), 0) AS netFund,
           COUNT(DISTINCT c.Person_ID) AS personCount
      FROM dbo.XF_Consume c
      LEFT JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID" + where, parameters.ToArray());

            return new
            {
                total = row == null ? 0 : Convert.ToInt32(row["total"], CultureInfo.InvariantCulture),
                positiveFund = row == null ? 0m : Convert.ToDecimal(row["positiveFund"], CultureInfo.InvariantCulture),
                negativeFund = row == null ? 0m : Convert.ToDecimal(row["negativeFund"], CultureInfo.InvariantCulture),
                netFund = row == null ? 0m : Convert.ToDecimal(row["netFund"], CultureInfo.InvariantCulture),
                personCount = row == null ? 0 : Convert.ToInt32(row["personCount"], CultureInfo.InvariantCulture),
            };
        }
    }

    public class ConsumeRecordQuery
    {
        public DateTime? beginTime { get; set; }
        public DateTime? endTime { get; set; }
        /// <summary>consume（默认，按消费时间）/ download（按上传时间）</summary>
        public string timeMode { get; set; }
        public string keyword { get; set; }
        /// <summary>部门编号（含下级），后端按 Dept_No LIKE 'deptNo%' 过滤</summary>
        public string deptNo { get; set; }
        public string personNo { get; set; }
        public int? personId { get; set; }
        public string mocNo { get; set; }
        public string repastNo { get; set; }
        public int? wareId { get; set; }
        public decimal? fundFrom { get; set; }
        public decimal? fundTo { get; set; }
        public int? consumeMode { get; set; }
        public int? dataType { get; set; }
        public int? bizType { get; set; }
        public string opUser { get; set; }
        public string systemNo { get; set; }
        public int page { get; set; } = 1;
        public int pageSize { get; set; } = 50;
    }

    public class ConsumeTraceRow
    {
        public long logId { get; set; }
        public string traceId { get; set; }
        public int opType { get; set; }
        public string targetTable { get; set; }
        public long? targetId { get; set; }
        public string beforeJson { get; set; }
        public string afterJson { get; set; }
        public decimal? fundDelta { get; set; }
        public decimal? balanceAfter { get; set; }
        public int result { get; set; }
        public string errorCode { get; set; }
        public string errorMsg { get; set; }
        public string operatorNo { get; set; }
        public DateTime opTime { get; set; }
        public string remark { get; set; }
    }

}
