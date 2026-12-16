using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Web;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Card
{
    /// <summary>
    /// 支付订单与日志。订单来自 XF_PayRecordTemp 与 XF_PayRecord，查询时 UNION ALL 后按 OrderID 去重，
    /// 正式表优先。BS 只读订单表，不改写 Pay_state；人工对账结果追加写入 BS_PayOrderNote。
    /// </summary>
    [RoutePrefix("api/card/pay-orders")]
    public class BsPayOrdersController : ApiController
    {
        /// <summary>订单联合视图：临时表在前、正式表在后。</summary>
        private const string UnionSql = @"
WITH U AS (
    SELECT ID_Key AS IdKey, 'TEMP' AS Source, Person_id, Card_No, OrderID, BarCode, Consume_Fund, Consume_Time,
           Pay_state, recv_info, System_No, Consume_Mode, Before_Fund, Repast_No, Ware_ID, Moc_No, Subsidy_Fund, pay_type
      FROM dbo.XF_PayRecordTemp
    UNION ALL
    SELECT ID_Key, 'REC', Person_id, Card_No, OrderID, BarCode, Consume_Fund, Consume_Time,
           Pay_state, recv_info, System_No, Consume_Mode, Before_Fund, Repast_No, Ware_ID, Moc_No, Subsidy_Fund, pay_type
      FROM dbo.XF_PayRecord
)
";

        /// <summary>正式表已有同号订单时排除临时表记录。</summary>
        private const string DedupeSql = @"
 WHERE NOT (u.Source = 'TEMP' AND ISNULL(u.OrderID, '') <> ''
            AND EXISTS (SELECT 1 FROM dbo.XF_PayRecord r WHERE r.OrderID = u.OrderID))
";

        /// <summary>GET api/card/pay-orders：订单分页查询，默认当天，最长 31 天。</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("card:payOrder:view")]
        public IHttpActionResult List(
            string dateFrom = null,
            string dateTo = null,
            string cardNo = null,
            string orderId = null,
            string keyword = null,
            int? payState = null,
            string payType = null,
            int page = 1,
            int pageSize = 20)
        {
            page = CardRules.ClampPage(page);
            pageSize = CardRules.ClampPageSize(pageSize, 20);
            if (pageSize > 100) pageSize = 100;

            using (var db = SqlAccess.Open())
            {
                var parameters = new List<SqlParameter>();
                string from;
                string to;
                var rangeError = BuildRange(db, dateFrom, dateTo, parameters, out from, out to);
                if (rangeError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", rangeError);

                var filters = new List<string>
                {
                    "u.Consume_Time >= @from",
                    "u.Consume_Time < DATEADD(day, 1, @to)",
                };
                AppendFilters(filters, parameters, cardNo, orderId, keyword, payState, payType);

                var where = DedupeSql + " AND " + string.Join(" AND ", filters);
                var total = db.ScalarInt(UnionSql + @"
SELECT COUNT(1) FROM U u LEFT JOIN dbo.ST_Person p ON p.Person_ID = u.Person_id
" + where, parameters.ToArray());

                parameters.Add(SqlSession.P("@offset", (page - 1) * pageSize));
                parameters.Add(SqlSession.P("@size", pageSize));
                // 分页用 ROW_NUMBER（SQL Server 2008 R2 不支持 OFFSET/FETCH）
                var items = db.Query<PayOrderRow>(UnionSql + @"
SELECT * FROM (
SELECT u.IdKey AS idKey, u.Source AS source, u.Person_id AS personId, p.Person_No AS personNo,
       p.Person_Name AS personName, u.Card_No AS cardNo, u.OrderID AS orderId,
       u.Consume_Fund AS consumeFund, u.Subsidy_Fund AS subsidyFund, u.Consume_Time AS consumeTime,
       u.Pay_state AS payState, u.pay_type AS payType, u.Moc_No AS mocNo, u.System_No AS systemNo,
       u.Consume_Mode AS consumeMode, u.Before_Fund AS beforeFund, u.Repast_No AS repastNo, u.Ware_ID AS wareId,
       LEFT(ISNULL(u.recv_info, ''), 200) AS recvInfo,
       n.Note_Type AS noteType, n.Note_Text AS noteText, n.Op_User AS noteUser, n.Op_Time AS noteTime,
       ROW_NUMBER() OVER (ORDER BY u.Consume_Time DESC, u.IdKey DESC) AS __rn
  FROM U u
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = u.Person_id
  OUTER APPLY (SELECT TOP 1 Note_Type, Note_Text, Op_User, Op_Time
                 FROM dbo.BS_PayOrderNote b WHERE b.OrderID = u.OrderID
                ORDER BY b.Op_Time DESC, b.ID_KEY DESC) n
" + where + @"
) t WHERE t.__rn BETWEEN @offset + 1 AND @offset + @size", parameters.ToArray());

                return BsApi.Ok(new { total, items, dateFrom = from, dateTo = to });
            }
        }

        /// <summary>GET api/card/pay-orders/summary：区间统计（订单数、成功金额、失败、超时）。</summary>
        [HttpGet]
        [Route("summary")]
        [BsRequire("card:payOrder:view")]
        public IHttpActionResult Summary(string dateFrom = null, string dateTo = null)
        {
            using (var db = SqlAccess.Open())
            {
                var parameters = new List<SqlParameter>();
                string from;
                string to;
                var rangeError = BuildRange(db, dateFrom, dateTo, parameters, out from, out to);
                if (rangeError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", rangeError);

                var row = db.QuerySingle<PayOrderSummaryRow>(UnionSql + @"
SELECT COUNT(1) AS orderCount,
       ISNULL(SUM(CASE WHEN u.Pay_state = 1 THEN u.Consume_Fund ELSE 0 END), 0) AS successAmount,
       ISNULL(SUM(CASE WHEN u.Pay_state = 2 THEN 1 ELSE 0 END), 0) AS failCount,
       ISNULL(SUM(CASE WHEN u.Pay_state = 3 THEN 1 ELSE 0 END), 0) AS timeoutCount,
       ISNULL(SUM(CASE WHEN u.Pay_state = 0 THEN 1 ELSE 0 END), 0) AS pendingCount
  FROM U u
" + DedupeSql + @"
   AND u.Consume_Time >= @from AND u.Consume_Time < DATEADD(day, 1, @to)", parameters.ToArray());

                return BsApi.Ok(new
                {
                    dateFrom = from,
                    dateTo = to,
                    orderCount = row == null ? 0 : row.orderCount,
                    successAmount = row == null ? 0m : row.successAmount,
                    failCount = row == null ? 0 : row.failCount,
                    timeoutCount = row == null ? 0 : row.timeoutCount,
                    pendingCount = row == null ? 0 : row.pendingCount,
                });
            }
        }

        /// <summary>GET api/card/pay-orders/export：导出 CSV（最多 5000 条，回执截断 200 字符）。</summary>
        [HttpGet]
        [Route("export")]
        [BsRequire("card:payOrder:export")]
        public HttpResponseMessage Export(
            string dateFrom = null,
            string dateTo = null,
            string cardNo = null,
            string orderId = null,
            string keyword = null,
            int? payState = null,
            string payType = null)
        {
            using (var db = SqlAccess.Open())
            {
                var parameters = new List<SqlParameter>();
                string from;
                string to;
                var rangeError = BuildRange(db, dateFrom, dateTo, parameters, out from, out to);
                if (rangeError != null)
                    throw new HttpResponseException(BsApi.Response(HttpStatusCode.BadRequest, "40005", rangeError));

                var filters = new List<string> { "u.Consume_Time >= @from", "u.Consume_Time < DATEADD(day, 1, @to)" };
                AppendFilters(filters, parameters, cardNo, orderId, keyword, payState, payType);

                var limit = CardBiz.ConfigInt(db, "Card.PayOrder.ExportLimit", 5000);
                if (limit <= 0) limit = 5000;
                parameters.Add(SqlSession.P("@limit", limit));

                var rows = db.Query<PayOrderRow>(UnionSql + @"
SELECT TOP (@limit)
       u.IdKey AS idKey, u.Source AS source, u.Person_id AS personId, p.Person_No AS personNo,
       p.Person_Name AS personName, u.Card_No AS cardNo, u.OrderID AS orderId,
       u.Consume_Fund AS consumeFund, u.Subsidy_Fund AS subsidyFund, u.Consume_Time AS consumeTime,
       u.Pay_state AS payState, u.pay_type AS payType, u.Moc_No AS mocNo, u.System_No AS systemNo,
       LEFT(ISNULL(u.recv_info, ''), 200) AS recvInfo
  FROM U u
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = u.Person_id
" + DedupeSql + " AND " + string.Join(" AND ", filters) + @"
 ORDER BY u.Consume_Time DESC, u.IdKey DESC", parameters.ToArray());

                var builder = new StringBuilder();
                builder.AppendLine("订单号,卡号,人员编号,人员姓名,消费金额,补贴抵扣,支付类型,状态,消费时间,机台,回执摘要");
                foreach (var row in rows)
                {
                    builder.Append(Csv(row.orderId)).Append(',')
                        .Append(Csv(row.cardNo)).Append(',')
                        .Append(Csv(row.personNo)).Append(',')
                        .Append(Csv(row.personName)).Append(',')
                        .Append((row.consumeFund ?? 0m).ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
                        .Append((row.subsidyFund ?? 0m).ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
                        .Append(Csv(row.payType)).Append(',')
                        .Append(Csv(FundBiz.PayStateText(row.payState))).Append(',')
                        .Append(row.consumeTime == null ? string.Empty : row.consumeTime.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(',')
                        .Append(Csv(row.mocNo)).Append(',')
                        .Append(Csv(row.recvInfo))
                        .Append("\r\n");
                }

                var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(builder.ToString())).ToArray();
                var fileName = "支付订单_" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".csv";

                BsAudit.Log("card-fund", "pay-order-export", "XF_PayRecord", null,
                    new { dateFrom, dateTo, cardNo, orderId, keyword, payState, payType }, new { rows = rows.Count });

                return FileContent(bytes, "text/csv", fileName);
            }
        }

        /// <summary>GET api/card/pay-orders/{idKey}：订单详情，source 区分临时表 TEMP 与正式表 REC。</summary>
        [HttpGet]
        [Route("{idKey:int}")]
        [BsRequire("card:payOrder:view")]
        public IHttpActionResult Detail(int idKey, string source = null)
        {
            using (var db = SqlAccess.Open())
            {
                var src = (source ?? string.Empty).Trim().ToUpperInvariant();
                string table = src == "TEMP" ? "dbo.XF_PayRecordTemp" : (src == "REC" ? "dbo.XF_PayRecord" : null);

                PayOrderRow row = null;
                if (table != null)
                {
                    row = db.QuerySingle<PayOrderRow>(@"
SELECT u.ID_Key AS idKey, @source AS source, u.Person_id AS personId, p.Person_No AS personNo,
       p.Person_Name AS personName, u.Card_No AS cardNo, u.OrderID AS orderId, u.BarCode AS barCode,
       u.Consume_Fund AS consumeFund, u.Subsidy_Fund AS subsidyFund, u.Consume_Time AS consumeTime,
       u.Pay_state AS payState, u.recv_info AS recvInfo, u.System_No AS systemNo, u.Consume_Mode AS consumeMode,
       u.Before_Fund AS beforeFund, u.Repast_No AS repastNo, u.Ware_ID AS wareId, u.Moc_No AS mocNo, u.pay_type AS payType
  FROM " + table + @" u
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = u.Person_id
 WHERE u.ID_Key = @id", SqlSession.P("@source", src), SqlSession.P("@id", idKey));
                }
                else
                {
                    row = FindOrder(db, idKey);
                }
                if (row == null) return BsApi.NotFound("订单不存在");

                var notes = db.Query<PayOrderNoteRow>(@"
SELECT ID_KEY AS idKey, OrderID AS orderId, Pay_State_Snapshot AS payStateSnapshot, Note_Type AS noteType,
       Note_Text AS noteText, Op_User AS opUser, Op_Time AS opTime
  FROM dbo.BS_PayOrderNote WHERE OrderID = @order
 ORDER BY Op_Time DESC, ID_KEY DESC", SqlSession.P("@order", row.orderId));

                return BsApi.Ok(new { order = row, notes });
            }
        }

        /// <summary>GET api/card/pay-orders/{idKey}/notes：对账标记历史。</summary>
        [HttpGet]
        [Route("{idKey:int}/notes")]
        [BsRequire("card:payOrder:view")]
        public IHttpActionResult Notes(int idKey, string source = null)
        {
            using (var db = SqlAccess.Open())
            {
                var order = ResolveOrder(db, idKey, source);
                if (order == null) return BsApi.NotFound("订单不存在");

                var notes = db.Query<PayOrderNoteRow>(@"
SELECT ID_KEY AS idKey, OrderID AS orderId, Pay_State_Snapshot AS payStateSnapshot, Note_Type AS noteType,
       Note_Text AS noteText, Op_User AS opUser, Op_Time AS opTime
  FROM dbo.BS_PayOrderNote WHERE OrderID = @order
 ORDER BY Op_Time DESC, ID_KEY DESC", SqlSession.P("@order", order.orderId));
                return BsApi.Ok(notes);
            }
        }

        /// <summary>POST api/card/pay-orders/{idKey}/notes：人工对账标记（只追加，不改订单状态）。</summary>
        [HttpPost]
        [Route("{idKey:int}/notes")]
        [BsRequire("card:payOrder:note")]
        public IHttpActionResult AddNote(int idKey, [FromBody] PayOrderNoteRequest request, string source = null)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var type = (request.NoteType ?? string.Empty).Trim().ToUpperInvariant();
            if (type != "CHECKED" && type != "REPOSTED" && type != "SUSPECT")
                return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "对账标记只能是 CHECKED、REPOSTED 或 SUSPECT");

            using (var db = SqlAccess.Open())
            {
                var order = ResolveOrder(db, idKey, source);
                if (order == null) return BsApi.NotFound("订单不存在");

                var state = order.payState ?? 0;
                if (state == 0) return BsApi.Fail(HttpStatusCode.Conflict, "40928", "待提交支付平台的订单无需对账标记");
                if (state == 1 && type != "CHECKED")
                    return BsApi.Fail(HttpStatusCode.Conflict, "40928", "支付成功的订单只能标记为已核对");
                if (state == 2 && type == "REPOSTED")
                    return BsApi.Fail(HttpStatusCode.Conflict, "40928", "支付失败的订单不能标记为已补记");

                var inserted = db.Scalar(@"
INSERT INTO dbo.BS_PayOrderNote (OrderID, Pay_State_Snapshot, Note_Type, Note_Text, Op_User, Ext1)
OUTPUT INSERTED.ID_KEY
VALUES (@order, @state, @type, @text, @user, @source)",
                    SqlSession.P("@order", order.orderId),
                    SqlSession.P("@state", state),
                    SqlSession.P("@type", type),
                    SqlSession.P("@text", CardBiz.Cut(request.NoteText, 200)),
                    SqlSession.P("@user", CardBiz.Cut(BsIdentity.CurrentUserNo(), 20) ?? string.Empty),
                    SqlSession.P("@source", CardBiz.Cut(order.source, 100)));
                var noteId = inserted == null ? 0 : Convert.ToInt64(inserted, CultureInfo.InvariantCulture);

                BsAudit.Log("card-fund", "pay-order-note", "BS_PayOrderNote",
                    noteId.ToString(CultureInfo.InvariantCulture),
                    new { payState = state }, new { orderId = order.orderId, noteType = type, noteText = request.NoteText });

                return BsApi.Ok(new
                {
                    idKey = noteId,
                    orderId = order.orderId,
                    noteType = type,
                    noteTypeText = FundBiz.NoteTypeText(type),
                    payState = state,
                    opUser = BsIdentity.CurrentUserNo(),
                    opTime = DateTime.Now,
                });
            }
        }

        /// <summary>公共筛选条件：卡号、订单号、关键字、状态、支付类型。</summary>
        private static void AppendFilters(List<string> filters, List<SqlParameter> parameters,
            string cardNo, string orderId, string keyword, int? payState, string payType)
        {
            if (!string.IsNullOrWhiteSpace(cardNo))
            {
                filters.Add("u.Card_No LIKE @cardNo");
                parameters.Add(SqlSession.P("@cardNo", "%" + cardNo.Trim() + "%"));
            }
            if (!string.IsNullOrWhiteSpace(orderId))
            {
                filters.Add("u.OrderID LIKE @orderId");
                parameters.Add(SqlSession.P("@orderId", "%" + orderId.Trim() + "%"));
            }
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                filters.Add("(p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR u.Card_No LIKE @kw)");
                parameters.Add(SqlSession.P("@kw", "%" + keyword.Trim() + "%"));
            }
            if (payState != null)
            {
                filters.Add("u.Pay_state = @payState");
                parameters.Add(SqlSession.P("@payState", payState.Value));
            }
            if (!string.IsNullOrWhiteSpace(payType))
            {
                filters.Add("u.pay_type = @payType");
                parameters.Add(SqlSession.P("@payType", payType.Trim()));
            }
        }

        /// <summary>定位订单：未指定来源时正式表优先，其次临时表。</summary>
        private static PayOrderRow ResolveOrder(SqlSession db, int idKey, string source)
        {
            var src = (source ?? string.Empty).Trim().ToUpperInvariant();
            if (src == "TEMP" || src == "REC")
            {
                var table = src == "TEMP" ? "dbo.XF_PayRecordTemp" : "dbo.XF_PayRecord";
                return db.QuerySingle<PayOrderRow>(@"
SELECT u.ID_Key AS idKey, @source AS source, u.OrderID AS orderId, u.Pay_state AS payState, u.Card_No AS cardNo
  FROM " + table + @" u WHERE u.ID_Key = @id",
                    SqlSession.P("@source", src), SqlSession.P("@id", idKey));
            }
            return FindOrder(db, idKey);
        }

        private static PayOrderRow FindOrder(SqlSession db, int idKey)
        {
            return db.QuerySingle<PayOrderRow>(@"
SELECT TOP 1 u.IdKey AS idKey, u.Source AS source, u.OrderID AS orderId, u.Pay_state AS payState, u.Card_No AS cardNo
  FROM (SELECT ID_Key AS IdKey, 'TEMP' AS Source, OrderID, Pay_state, Card_No FROM dbo.XF_PayRecordTemp WHERE ID_Key = @id
        UNION ALL
        SELECT ID_Key, 'REC', OrderID, Pay_state, Card_No FROM dbo.XF_PayRecord WHERE ID_Key = @id) u
 ORDER BY CASE u.Source WHEN 'REC' THEN 0 ELSE 1 END", SqlSession.P("@id", idKey));
        }

        /// <summary>日期范围：默认当天；显式区间不得超过参数 Card.PayOrder.RangeDays（默认 31 天）。</summary>
        private static string BuildRange(SqlSession db, string dateFrom, string dateTo, List<SqlParameter> parameters,
            out string from, out string to)
        {
            from = string.Empty;
            to = string.Empty;
            var start = CardRules.ParseDate(dateFrom);
            if (start == null) start = DateTime.Today;
            var end = CardRules.ParseDate(dateTo);
            if (end == null) end = start;

            if (end.Value < start.Value) return "结束日期不能早于开始日期";
            var maxDays = CardBiz.ConfigInt(db, "Card.PayOrder.RangeDays", 31);
            if (maxDays <= 0) maxDays = 31;
            if ((end.Value.Date - start.Value.Date).TotalDays + 1 > maxDays)
                return "查询时间跨度不能超过 " + maxDays + " 天";

            parameters.Add(SqlSession.P("@from", start.Value.Date));
            parameters.Add(SqlSession.P("@to", end.Value.Date));
            from = start.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            to = end.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return null;
        }

        private static string Csv(string value)
        {
            var text = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
            if (text.IndexOf(',') >= 0 || text.IndexOf('"') >= 0)
                text = "\"" + text.Replace("\"", "\"\"") + "\"";
            return text;
        }

        private static HttpResponseMessage FileContent(byte[] bytes, string contentType, string fileName)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

            // 中文文件名走 RFC 5987：ASCII 兜底 + filename*，避免头部校验抛异常
            var safeName = string.IsNullOrWhiteSpace(fileName) ? "export" : fileName;
            var ascii = new string(safeName.Select(c => c <= 127 ? c : '_').ToArray());
            var header = "attachment; filename=\"" + ascii + "\"; filename*=UTF-8''" + Uri.EscapeDataString(safeName);
            response.Content.Headers.TryAddWithoutValidation("Content-Disposition", header);
            return response;
        }
    }

    /// <summary>对账标记请求体。</summary>
    public class PayOrderNoteRequest
    {
        public string NoteType { get; set; }
        public string NoteText { get; set; }
    }
}
