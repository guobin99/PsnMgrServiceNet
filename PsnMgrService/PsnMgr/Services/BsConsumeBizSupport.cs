using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace PsnMgr.Bs
{
    /// <summary>
    /// 业务处理公共规则（《消费管理-业务处理》4.3/9.x）。四个写动作共用一套：
    /// 结算日、参数、分页、余额调整与留痕，避免五个控制器各写一份后口径漂移。
    /// 与 NetCore 版 <c>PsnMgrService.Services.ConsumeBiz</c> 一一对应，方法名与语义必须保持一致。
    /// </summary>
    public static class ConsumeBiz
    {
        public static string Trim(string value) { return (value ?? string.Empty).Trim(); }

        public static string Cut(string value, int length)
        {
            if (string.IsNullOrEmpty(value)) return value;
            return value.Length <= length ? value : value.Substring(0, length);
        }

        public static int ClampPage(int page) { return page < 1 ? 1 : page; }

        /// <summary>文档 V0402：pageSize 只允许 50/100/200，其余回落到默认值。</summary>
        public static int ClampPageSize(int pageSize, int fallback = 50)
        {
            return pageSize == 50 || pageSize == 100 || pageSize == 200 ? pageSize : fallback;
        }

        /// <summary>结算日：ST_SysParam.Param_Code='SettleDate'（CS 源码 ST_CreateObject.SQL 第 701 行同源）。</summary>
        public static DateTime? SettleDate(SqlSession db)
        {
            var text = db.Scalar("SELECT TOP 1 Param_Value FROM dbo.ST_SysParam WHERE Param_Code = 'SettleDate'") as string;
            if (string.IsNullOrWhiteSpace(text)) return null;
            text = text.Trim();
            DateTime date;
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return date.Date;
            if (DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.None, out date)) return date.Date;
            return null;
        }

        /// <summary>结算日为空时视为“从未结算”，一律允许纠错；有值时严格比较（文档 V0502/V0602）。</summary>
        public static bool IsSettled(DateTime? settleDate, DateTime consumeTime)
        {
            return settleDate.HasValue && consumeTime <= settleDate.Value;
        }

        public static string ParamText(SqlSession db, string key, string fallback)
        {
            var value = db.Scalar("SELECT TOP 1 Config_Value FROM dbo.BS_SysConfig WHERE Config_Key = @k", SqlSession.P("@k", key)) as string;
            return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        }

        public static int ParamInt(SqlSession db, string key, int fallback)
        {
            var text = ParamText(db, key, string.Empty);
            int value;
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > 0 ? value : fallback;
        }

        public static decimal ParamDecimal(SqlSession db, string key, decimal fallback)
        {
            var text = ParamText(db, key, string.Empty);
            decimal value;
            return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out value) && value >= 0 ? value : fallback;
        }

        /// <summary>布尔参数按 1/0、true/false 双读，缺省值由调用方给定。</summary>
        public static bool ParamBool(SqlSession db, string key, bool fallback)
        {
            var text = ParamText(db, key, string.Empty).ToLowerInvariant();
            if (text == "1" || text == "true" || text == "yes") return true;
            if (text == "0" || text == "false" || text == "no") return false;
            return fallback;
        }

        /// <summary>Trace_ID 由前端生成并放在 X-Trace-Id 头（文档 3.4），缺失时服务端补一个，仍能留痕。</summary>
        public static string TraceId(System.Web.HttpContextBase context)
        {
            string header = null;
            try
            {
                if (context != null && context.Request != null) header = context.Request.Headers["X-Trace-Id"];
            }
            catch
            {
                header = null;
            }
            if (!string.IsNullOrWhiteSpace(header)) return Cut(header.Trim(), 40);
            return Guid.NewGuid().ToString("N");
        }

        /// <summary>无参重载：直接读当前请求，供后台任务或非 ApiController 调用。</summary>
        public static string TraceId()
        {
            var current = System.Web.HttpContext.Current;
            if (current == null) return Guid.NewGuid().ToString("N");
            string header = null;
            try
            {
                header = current.Request.Headers["X-Trace-Id"];
            }
            catch
            {
                header = null;
            }
            if (!string.IsNullOrWhiteSpace(header)) return Cut(header.Trim(), 40);
            return Guid.NewGuid().ToString("N");
        }

        public static string RequestId(System.Web.HttpContextBase context)
        {
            var current = System.Web.HttpContext.Current;
            if (current != null && !string.IsNullOrWhiteSpace(current.Request.UserHostAddress))
                return current.Request.UserHostAddress + "-" + Guid.NewGuid().ToString("N");
            return Guid.NewGuid().ToString("N");
        }

        public static string RequestId()
        {
            return RequestId(null);
        }

        /// <summary>脱敏卡号：末四位保留（文档 4.3）。无权限导出时用同一规则。</summary>
        public static string MaskCardNo(string cardNo)
        {
            var text = Trim(cardNo);
            if (text.Length <= 4) return text;
            return new string('*', text.Length - 4) + text.Substring(text.Length - 4);
        }

        /// <summary>
        /// 小账户还原额（文档 3.6 / Q03）。CS 的 Card_SmallAccount 记的是该笔的交易后小账户余额，
        /// 而 CS 纠错代码完全不处理这一列；BS 按“原流水 Card_SmallAccount 占 Consume_Fund 的比例”还原，
        /// 原值为 0 或 NULL 时返回 0（即不动小账户）。比例按不超过 1 截断，避免把小账户余额整额退回。
        /// </summary>
        public static decimal SmallAccountRefund(decimal consumeFund, decimal? smallAccount)
        {
            if (consumeFund <= 0 || !smallAccount.HasValue || smallAccount.Value <= 0) return 0m;
            var ratio = Math.Min(1m, smallAccount.Value / consumeFund);
            return Math.Round(consumeFund * ratio, 2);
        }
    }

    /// <summary>
    /// 预览确认码（文档 11.1 第 1 步）：预览接口下发，提交时回传，5 分钟有效并绑定 idKey 与操作人，
    /// 防止跳过预览直接提交。无状态实现（过期时间 + 摘要），两套后端算法一致，不需要会话存储。
    /// </summary>
    public static class ConsumeConfirmToken
    {
        private const string DefaultSecret = "PsnMgrConsumeBiz2026";

        public static string Issue(SqlSession db, long idKey, string userNo, string purpose, int minutes = 5)
        {
            return IssueAt(db, idKey, userNo, purpose, DateTime.Now.AddMinutes(minutes));
        }

        /// <summary>字符串键版本（导入批次号这类非数字主键用）。</summary>
        public static string IssueText(SqlSession db, string key, string userNo, string purpose, int minutes = 10)
        {
            return IssueRaw(db, key, userNo, purpose, DateTime.Now.AddMinutes(minutes));
        }

        public static bool ValidateText(SqlSession db, string token, string key, string userNo, string purpose)
        {
            var text = ConsumeBiz.Trim(token);
            var parts = text.Split('-');
            if (parts.Length != 2 || parts[0].Length != 12) return false;
            DateTime expire;
            if (!DateTime.TryParseExact(parts[0], "yyyyMMddHHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out expire))
                return false;
            if (expire < DateTime.Now) return false;
            return string.Equals(IssueRaw(db, key, userNo, purpose, expire), text, StringComparison.Ordinal);
        }

        public static bool Validate(SqlSession db, string token, long idKey, string userNo, string purpose)
        {
            var text = ConsumeBiz.Trim(token);
            var parts = text.Split('-');
            if (parts.Length != 2 || parts[0].Length != 12) return false;
            DateTime expire;
            if (!DateTime.TryParseExact(parts[0], "yyyyMMddHHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out expire))
                return false;
            if (expire < DateTime.Now) return false;
            return string.Equals(IssueAt(db, idKey, userNo, purpose, expire), text, StringComparison.Ordinal);
        }

        private static string IssueAt(SqlSession db, long idKey, string userNo, string purpose, DateTime expire)
        {
            return IssueRaw(db, idKey.ToString(CultureInfo.InvariantCulture), userNo, purpose, expire);
        }

        private static string IssueRaw(SqlSession db, string key, string userNo, string purpose, DateTime expire)
        {
            var secret = ConsumeBiz.ParamText(db, "Consume.Token.Secret", DefaultSecret);
            var stamp = expire.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
            var raw = string.Join("|", purpose, key ?? string.Empty, userNo ?? string.Empty, stamp, secret);
            return stamp + "-" + Hash(raw).Substring(0, 8);
        }

        private static string Hash(string raw)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
                var sb = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }
    }

    /// <summary>业务动作留痕（BS_BizOpLog，文档 9.2）。只追加，不更新不删除。</summary>
    public static class ConsumeBizLog
    {
        public const int OpCorrection = 1;
        public const int OpManual = 2;
        public const int OpImport = 3;
        public const int OpReversal = 4;
        public const int OpExport = 9;
        public const int OpException = 10;
        public const int OpReconcile = 11;

        /// <summary>同一 (Trace_ID, Op_Type) 重复写入会撞唯一索引 UX_BS_BizOpLog_Trace，
        /// 这里吞掉 2601/2627 —— 调用方已经在事务外先查重，重复提交会直接返回首次结果。
        /// 留痕失败不阻断主业务（文档 12.4）。</summary>
        public static void Write(SqlSession db, string traceId, int opType, string targetTable, long? targetId,
            object before = null, object after = null, decimal? fundDelta = null, decimal? balanceAfter = null,
            bool success = true, string errorCode = null, string errorMsg = null,
            string operatorNo = null, string remark = null)
        {
            try
            {
                db.Exec(@"
INSERT INTO dbo.BS_BizOpLog (Trace_ID, Op_Type, Target_Table, Target_ID, Before_Json, After_Json,
                             Fund_Delta, Balance_After, Result, Error_Code, Error_Msg, Operator, Remark)
VALUES (@trace, @op, @table, @id, @before, @after, @delta, @balance, @result, @code, @msg, @user, @remark)",
                    SqlSession.P("@trace", ConsumeBiz.Cut(traceId, 40) ?? string.Empty),
                    SqlSession.P("@op", (byte)opType),
                    SqlSession.P("@table", ConsumeBiz.Cut(targetTable, 30) ?? string.Empty),
                    SqlSession.P("@id", targetId),
                    SqlSession.P("@before", before == null ? null : JsonConvert.SerializeObject(before)),
                    SqlSession.P("@after", after == null ? null : JsonConvert.SerializeObject(after)),
                    SqlSession.P("@delta", fundDelta),
                    SqlSession.P("@balance", balanceAfter),
                    SqlSession.P("@result", (byte)(success ? 1 : 0)),
                    SqlSession.P("@code", ConsumeBiz.Cut(errorCode, 20)),
                    SqlSession.P("@msg", ConsumeBiz.Cut(errorMsg, 500)),
                    SqlSession.P("@user", ConsumeBiz.Cut(operatorNo, 20)),
                    SqlSession.P("@remark", ConsumeBiz.Cut(remark, 200)));
            }
            catch (SqlException ex)
            {
                if (ex.Number == 2601 || ex.Number == 2627) return; // 幂等键冲突：该动作已留痕，保持静默
                System.Diagnostics.Trace.TraceError("[BS_BizOpLog] " + ex.Message);
            }
            catch (Exception ex)
            {
                // 留痕是辅助链路，失败只记应用日志（文档 12.4）
                System.Diagnostics.Trace.TraceError("[BS_BizOpLog] " + ex.Message);
            }
        }

        /// <summary>幂等查询：同一 Trace_ID + 动作已成功落库时返回其快照，调用方据此直接回放结果。</summary>
        public sealed class TraceHit
        {
            public long logId { get; set; }
            public long? targetId { get; set; }
            public string afterJson { get; set; }
        }

        public static TraceHit FindSuccess(SqlSession db, string traceId, int opType)
        {
            return db.QuerySingle<TraceHit>(@"
SELECT TOP 1 Log_ID AS logId, Target_ID AS targetId, After_Json AS afterJson
  FROM dbo.BS_BizOpLog
 WHERE Trace_ID = @trace AND Op_Type = @op AND Result = 1
 ORDER BY Log_ID DESC",
                SqlSession.P("@trace", ConsumeBiz.Cut(traceId, 40) ?? string.Empty),
                SqlSession.P("@op", (byte)opType));
        }
    }

    public sealed class ConsumeCardRow
    {
        public int personId { get; set; }
        public string typeNo { get; set; }
        public decimal cardBalance { get; set; }
        public decimal? smallBalance { get; set; }
        public decimal? icBalance { get; set; }
        public int? cardState { get; set; }
        public DateTime? updateTime { get; set; }
        public string cardNo { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public int? deptId { get; set; }
    }

    /// <summary>
    /// 卡与人员读取。三个余额（Card_Balance / IC_Balance / Card_SmallBalance）必须同向调整，
    /// 只改一个会造成对账不平（文档 2.1、3.6）。注意卡上小账户列名是 Card_SmallBalance，
    /// 流水表里才叫 Card_SmallAccount，两处不能混用。
    /// </summary>
    public static class ConsumeCard
    {
        public const string SelectSql = @"
SELECT c.Person_ID AS personId, c.Type_No AS typeNo, ISNULL(c.Card_Balance, 0) AS cardBalance,
       ISNULL(c.Card_SmallBalance, 0) AS smallBalance, ISNULL(c.IC_Balance, 0) AS icBalance,
       ISNULL(c.Card_State, 0) AS cardState, c.Update_Time AS updateTime,
       p.Card_No AS cardNo, p.Person_No AS personNo, p.Person_Name AS personName, p.Dept_ID AS deptId
  FROM dbo.ST_Card c
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID";

        public static ConsumeCardRow Get(SqlSession db, int personId)
        {
            return db.QuerySingle<ConsumeCardRow>(SelectSql + " WHERE c.Person_ID = @id", SqlSession.P("@id", personId));
        }

        public static ConsumeCardRow GetByCardNo(SqlSession db, string cardNo)
        {
            var no = ConsumeBiz.Trim(cardNo);
            if (no.Length == 0) return null;
            return db.QuerySingle<ConsumeCardRow>(SelectSql + " WHERE p.Card_No = @no", SqlSession.P("@no", no));
        }

        /// <summary>事务内行锁：先拿到该人员的卡行再算差额，避免两个并发请求都读到旧余额（文档 3.4 / 12.2）。</summary>
        public static ConsumeCardRow Lock(SqlSession db, int personId)
        {
            return db.QuerySingle<ConsumeCardRow>(
                SelectSql.Replace("FROM dbo.ST_Card c", "FROM dbo.ST_Card c WITH (UPDLOCK, ROWLOCK)") +
                " WHERE c.Person_ID = @id", SqlSession.P("@id", personId));
        }

        /// <summary>fundDelta 正数为加钱、负数为扣钱；smallDelta 只作用在小账户。</summary>
        public static int Adjust(SqlSession db, int personId, decimal fundDelta, decimal smallDelta = 0m)
        {
            return db.Exec(@"
UPDATE dbo.ST_Card
   SET Card_Balance      = ISNULL(Card_Balance, 0) + @fund,
       IC_Balance        = ISNULL(IC_Balance, 0) + @fund,
       Card_SmallBalance = ISNULL(Card_SmallBalance, 0) + @small,
       Update_Time       = GETDATE()
 WHERE Person_ID = @person",
                SqlSession.P("@fund", fundDelta),
                SqlSession.P("@small", smallDelta),
                SqlSession.P("@person", personId));
        }

        /// <summary>只回写 IC 余额（IC 卡机型补录时写卡成功后同步，避免整行再更新一次）。</summary>
        public static int SetIcBalance(SqlSession db, int personId, decimal icBalance)
        {
            return db.Exec("UPDATE dbo.ST_Card SET IC_Balance = @ic, Update_Time = GETDATE() WHERE Person_ID = @person",
                SqlSession.P("@ic", icBalance), SqlSession.P("@person", personId));
        }
    }

    /// <summary>流水视图行（V_BS_ConsumeFlow，文档 4.2）。</summary>
    public class ConsumeFlowRow
    {
        public long idKey { get; set; }
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public int? deptId { get; set; }
        public string deptName { get; set; }
        public string systemNo { get; set; }
        public int consumeMode { get; set; }
        public DateTime consumeTime { get; set; }
        public decimal consumeFund { get; set; }
        public decimal? beforeFund { get; set; }
        public int? consumeCopy { get; set; }
        public double? consumeTimeLen { get; set; }
        public double? consumeCapacity { get; set; }
        public string repastNo { get; set; }
        public string repastName { get; set; }
        public int? wareId { get; set; }
        public string wareName { get; set; }
        public string mocNo { get; set; }
        public string mocName { get; set; }
        public string comNo { get; set; }
        public decimal cardBalance { get; set; }
        public decimal? dbBalance { get; set; }
        public decimal? smallAccount { get; set; }
        public int dataType { get; set; }
        public string remark { get; set; }
        public DateTime? downloadTime { get; set; }
        public string orderId { get; set; }
        public string barCode { get; set; }
        public int? bizType { get; set; }
        public string batchNo { get; set; }
        public string opUser { get; set; }
    }

    public static class ConsumeFlow
    {
        public const string SelectSql = @"
SELECT c.ID_KEY AS idKey, c.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
       p.Dept_ID AS deptId, d.Dept_Name AS deptName, c.System_No AS systemNo, c.Consume_Mode AS consumeMode,
       c.Consume_Time AS consumeTime, c.Consume_Fund AS consumeFund, c.Before_Fund AS beforeFund,
       c.Consume_Copy AS consumeCopy, c.Consume_TimeLen AS consumeTimeLen, c.Consume_Capacity AS consumeCapacity,
       c.Repast_No AS repastNo, r.Repast_Name AS repastName, c.Ware_ID AS wareId, w.Ware_Name AS wareName,
       c.MOC_No AS mocNo, m.MOC_Name AS mocName, c.COM_No AS comNo,
       ISNULL(c.Card_Balance, 0) AS cardBalance, c.DB_Balance AS dbBalance, c.Card_SmallAccount AS smallAccount,
       ISNULL(c.Data_Type, 0) AS dataType, c.Remark AS remark, c.Download_Time AS downloadTime,
       c.OrderID AS orderId, c.BarCode AS barCode, c.BS_Biz_Type AS bizType, c.BS_Batch_No AS batchNo,
       c.BS_Op_User AS opUser
  FROM dbo.XF_Consume c
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
  LEFT JOIN dbo.SF_Repast r ON r.Repast_No = c.Repast_No
  LEFT JOIN dbo.XF_WareInfo w ON w.Ware_ID = c.Ware_ID
  LEFT JOIN dbo.ST_MOC m ON m.MOC_No = c.MOC_No";

        /// <summary>明细行（XF_ConsumeDetail 11 列，文档 4.2）。</summary>
        public static List<ConsumeFlowDetailRow> Details(SqlSession db, long idKey)
        {
            var flow = db.QuerySingle<ConsumeFlowRow>(
                "SELECT TOP 1 c.Person_ID AS personId, c.COM_No AS comNo FROM dbo.XF_Consume c WHERE c.ID_KEY = @id",
                SqlSession.P("@id", idKey));
            if (flow == null) return new List<ConsumeFlowDetailRow>();
            return DetailRows(db, flow, idKey);
        }

        /// <summary>
        /// 菜品明细的统一口径：子表 XF_ConsumeDetail 有明细时取明细；
        /// 没有子表明细但主表 XF_Consume.Ware_ID &gt; 0 时，代表有菜品消费且只有一个菜品，
        /// 按主表补一条明细（覆盖终端上传、U盘导入、纠错冲销、冲正、导入回滚等只写主表的记录）。
        /// </summary>
        public static List<ConsumeFlowDetailRow> DetailRows(SqlSession db, ConsumeFlowRow flow, long idKey)
        {
            // 终端写入的明细按 order_no（= 主记录的 COM_No）关联；BS 补录的明细用 "BS:"+ID_KEY 作 order_no，
            // 两者都命中，避免为了关联去改写 CS 的 COM_No 语义。
            var rows = db.Query<ConsumeFlowDetailRow>(@"
SELECT cd.id_key AS detailId, cd.order_no AS orderNo, cd.ware_id AS wareId, w.Ware_No AS wareNo, w.Ware_Name AS wareName,
       cd.ware_copies AS wareCopies, cd.ware_before_price AS wareBeforePrice, cd.ware_price AS warePrice,
       cd.ware_funds AS wareFunds, cd.remark AS remark, cd.BS_Row_Type AS rowType
  FROM dbo.XF_ConsumeDetail cd
  LEFT JOIN dbo.XF_WareInfo w ON w.Ware_ID = cd.ware_id
 WHERE cd.person_id = @person
   AND ((@orderNo <> '' AND cd.order_no = @orderNo) OR cd.order_no = @bsOrder)
 ORDER BY cd.id_key",
                SqlSession.P("@person", flow.personId),
                SqlSession.P("@orderNo", ConsumeBiz.Cut(flow.comNo, 50) ?? string.Empty),
                SqlSession.P("@bsOrder", "BS:" + idKey.ToString(CultureInfo.InvariantCulture)));
            if (rows.Count > 0) return rows;
            return db.Query<ConsumeFlowDetailRow>(@"
SELECT 0 AS detailId, c.COM_No AS orderNo, c.Ware_ID AS wareId, w.Ware_No AS wareNo, w.Ware_Name AS wareName,
       CASE WHEN ISNULL(c.Consume_Copy, 0) <> 0 THEN c.Consume_Copy
            WHEN ISNULL(c.Consume_Fund, 0) < 0 THEN -1 ELSE 1 END AS wareCopies,
       CAST(c.Consume_Fund AS decimal(18, 2)) AS wareBeforePrice,
       CAST(CASE WHEN ISNULL(c.Consume_Copy, 0) <> 0
                 THEN c.Consume_Fund / CAST(c.Consume_Copy AS decimal(18, 4))
                 WHEN ISNULL(c.Consume_Fund, 0) < 0 THEN -c.Consume_Fund
                 ELSE c.Consume_Fund END AS decimal(18, 2)) AS warePrice,
       CAST(c.Consume_Fund AS decimal(18, 2)) AS wareFunds,
       N'主表菜品（无明细）' AS remark, CAST(-1 AS int) AS rowType
  FROM dbo.XF_Consume c
  LEFT JOIN dbo.XF_WareInfo w ON w.Ware_ID = c.Ware_ID
 WHERE c.ID_KEY = @id AND ISNULL(c.Ware_ID, 0) > 0",
                SqlSession.P("@id", idKey));
        }
    }

    public class ConsumeFlowDetailRow
    {
        public long detailId { get; set; }
        public string orderNo { get; set; }
        public int? wareId { get; set; }
        public string wareNo { get; set; }
        public string wareName { get; set; }
        public int? wareCopies { get; set; }
        public decimal? wareBeforePrice { get; set; }
        public decimal? warePrice { get; set; }
        public decimal? wareFunds { get; set; }
        public string remark { get; set; }
        public int? rowType { get; set; }
    }

    /// <summary>
    /// 纠错/冲正的物理写卡口径（与充值/取款一致）。与 NetCore 版 ConsumeCardWrite 一一对应。
    /// IC 卡且参数 Card.Fund.RequireCardWritten=1 时，必须先写物理卡才允许记账，
    /// 且写卡时上报的真实卡号必须与流水人员卡号一致，防止拿错卡。
    /// </summary>
    public static class ConsumeCardWrite
    {
        public static bool IsIcCard(SqlSession db, ConsumeCardRow card)
        {
            if (CardBiz.IsIcCardType(card.typeNo)) return true;
            return CardBiz.IsIcCardType(CardBiz.CardInfoCardType(db));
        }

        public static bool IsRequired(SqlSession db, ConsumeCardRow card)
        {
            return IsIcCard(db, card) && CardBiz.ConfigInt(db, "Card.Fund.RequireCardWritten", 1) == 1;
        }

        public static bool Check(SqlSession db, ConsumeCardRow card, bool cardWritten, string writeCardNo,
            out string code, out string message)
        {
            code = string.Empty; message = string.Empty;
            if (!IsRequired(db, card)) return true;
            if (!cardWritten)
            {
                code = "42207"; message = "IC 卡需先写卡，请放卡写入退款后余额再提交"; return false;
            }
            var expected = ConsumeBiz.Trim(card.cardNo);
            var actual = ConsumeBiz.Trim(writeCardNo);
            if (expected.Length > 0 && actual.Length > 0 && !string.Equals(expected, actual, StringComparison.Ordinal))
            {
                code = "42208"; message = "写卡卡号与该人员卡号不一致，请确认放对了卡"; return false;
            }
            return true;
        }

        /// <summary>
        /// 手工补消费专用：只要该人员是 IC 卡就强制要求先写卡（不看 Card.Fund.RequireCardWritten 参数）。
        /// 校验口径与 Check 相同：必须已写卡，且写卡读到的真实卡号与人员卡号一致。
        /// </summary>
        public static bool CheckForceIc(SqlSession db, ConsumeCardRow card, bool cardWritten, string writeCardNo,
            out string code, out string message)
        {
            code = string.Empty; message = string.Empty;
            if (!IsIcCard(db, card)) return true;
            if (!cardWritten)
            {
                code = "42207"; message = "IC 卡需先写卡，请放卡写入补记后余额再提交"; return false;
            }
            var expected = ConsumeBiz.Trim(card.cardNo);
            var actual = ConsumeBiz.Trim(writeCardNo);
            if (expected.Length > 0 && actual.Length > 0 && !string.Equals(expected, actual, StringComparison.Ordinal))
            {
                code = "42208"; message = "写卡卡号与该人员卡号不一致，请确认放对了卡"; return false;
            }
            return true;
        }
    }

    /// <summary>
    /// 二进制下载（导出 CSV / 导入模板）。WebAPI 2 的 ApiController 没有 ControllerBase.File，
    /// 统一在这里拼 Content-Disposition：中文文件名走 RFC 5987（ASCII 兜底 + filename*），
    /// 避免响应头校验把中文原样写进头部时抛异常。
    /// </summary>
    public static class BsConsumeFile
    {
        public static System.Net.Http.HttpResponseMessage Content(byte[] bytes, string contentType, string fileName)
        {
            var response = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.ByteArrayContent(bytes ?? new byte[0]),
            };
            var type = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;
            // text/csv 必须带字符集，否则 Excel 打开中文乱码
            if (type.StartsWith("text/", StringComparison.Ordinal) && type.IndexOf("charset", StringComparison.OrdinalIgnoreCase) < 0)
                type += "; charset=utf-8";
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
                type.Split(';')[0].Trim());
            try
            {
                if (type.IndexOf("charset", StringComparison.OrdinalIgnoreCase) >= 0)
                    response.Content.Headers.ContentType.CharSet = "utf-8";
            }
            catch
            {
                // 字符集标不上去不影响下载
            }

            var safeName = string.IsNullOrWhiteSpace(fileName) ? "export" : fileName;
            var ascii = new string(safeName.Select(c => c <= 127 ? c : '_').ToArray());
            var header = "attachment; filename=\"" + ascii + "\"; filename*=UTF-8''" + Uri.EscapeDataString(safeName);
            response.Content.Headers.TryAddWithoutValidation("Content-Disposition", header);
            return response;
        }
    }
}
