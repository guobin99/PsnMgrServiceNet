using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;

namespace PsnMgr.Bs
{
    /* =====================================================================
     * 卡务中心-资金业务 公共支撑（.NET Framework 版）
     * 与 NetCore 版 CardFundSupport.cs 同名同签名，便于两套后端逻辑对齐
     * ===================================================================== */

    /// <summary>资金动作类型，写入 BS_FundLog.Op_Type，与设计文档 10.2.1 一致。</summary>
    public static class FundOpType
    {
        public const string Recharge = "RECHARGE";
        public const string Withdraw = "WITHDRAW";
        public const string Transfer = "TRANSFER";
        public const string SubsidyIssue = "SUBSIDY_ISSUE";
        public const string SubsidyCollect = "SUBSIDY_COLLECT";
        public const string SubsidyRevoke = "SUBSIDY_REVOKE";
        public const string SubsidyClear = "SUBSIDY_CLEAR";
        public const string CashierAssign = "CASHIER_ASSIGN";

        public static string Text(string type)
        {
            switch ((type ?? string.Empty).ToUpperInvariant())
            {
                case Recharge: return "充值";
                case Withdraw: return "取款";
                case Transfer: return "小账户转账";
                case SubsidyIssue: return "补贴发放";
                case SubsidyCollect: return "补贴领取";
                case SubsidyRevoke: return "领取撤销";
                case SubsidyClear: return "补贴清理";
                case CashierAssign: return "出纳授权";
                default: return type ?? "-";
            }
        }
    }

    /// <summary>BS_FundLog 写入实体。</summary>
    public class FundLogEntry
    {
        public int PersonId { get; set; }
        public string CardNo { get; set; }
        public string OpType { get; set; }
        public decimal? Amount { get; set; }
        public decimal? BeforeBalance { get; set; }
        public decimal? AfterBalance { get; set; }
        public decimal? BeforeSmall { get; set; }
        public decimal? AfterSmall { get; set; }
        public decimal? BeforeSubsidy { get; set; }
        public decimal? AfterSubsidy { get; set; }
        public string VoucherNo { get; set; }
        public string RequestNo { get; set; }
        public string Source { get; set; }
        public string OpUser { get; set; }
        public string ClientIp { get; set; }
        public string Remark { get; set; }
        public string Ext1 { get; set; }
        public string Ext2 { get; set; }
    }

    public class FundLogRow
    {
        public long idKey { get; set; }
        public int personId { get; set; }
        public string cardNo { get; set; }
        public string opType { get; set; }
        public decimal? amount { get; set; }
        public decimal? beforeBalance { get; set; }
        public decimal? afterBalance { get; set; }
        public decimal? beforeSmall { get; set; }
        public decimal? afterSmall { get; set; }
        public decimal? beforeSubsidy { get; set; }
        public decimal? afterSubsidy { get; set; }
        public string voucherNo { get; set; }
        public string requestNo { get; set; }
        public string source { get; set; }
        public string opUser { get; set; }
        public DateTime? opTime { get; set; }
        public string clientIp { get; set; }
        public string remark { get; set; }
        public string ext1 { get; set; }
        public string ext2 { get; set; }
    }

    /// <summary>资金业务上下文：一个账户、两类余额、帐户类别限额的一次读取。</summary>
    public class FundContextRow
    {
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public int? deptId { get; set; }
        public string deptNo { get; set; }
        public string deptName { get; set; }
        public bool? personIsDel { get; set; }
        public string cardNo { get; set; }
        public string typeNo { get; set; }
        public string typeName { get; set; }
        public int? isOnlySubsidy { get; set; }
        public decimal? minBalance { get; set; }
        public int? validity { get; set; }
        public DateTime? validDate { get; set; }
        public int? cardState { get; set; }
        public decimal? balance { get; set; }
        public decimal? smallBalance { get; set; }
        public decimal? subsidyFund { get; set; }
        public decimal? icBalance { get; set; }
        public int pwdConfigured { get; set; }
        public decimal? smallAccountMax { get; set; }
        public string infoCardType { get; set; }
        public string lockReasonText { get; set; }
        public DateTime? lastOpTime { get; set; }
    }

    /// <summary>资金流水查询行，三类流水共用。</summary>
    public class FundRecordRow
    {
        public int idKey { get; set; }
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public string cardNo { get; set; }
        public decimal? amount { get; set; }
        public decimal? beforeBalance { get; set; }
        public DateTime? opTime { get; set; }
        public string userNo { get; set; }
        public string remark { get; set; }
        public string dataType { get; set; }
        public string voucherNo { get; set; }
    }

    /// <summary>补贴批次汇总。</summary>
    public class SubsidyBatchRow
    {
        public string batchNo { get; set; }
        public DateTime subsidyDate { get; set; }
        public decimal amount { get; set; }
        public int dataType { get; set; }
        public string scopeDesc { get; set; }
        public int personCount { get; set; }
        public decimal totalAmount { get; set; }
        public int successCount { get; set; }
        public int failCount { get; set; }
        public string status { get; set; }
        public string remark { get; set; }
        public string createUser { get; set; }
        public DateTime? createTime { get; set; }
        public DateTime? finishTime { get; set; }
    }

    public class SubsidyBatchItemRow
    {
        public string batchNo { get; set; }
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public string cardNo { get; set; }
        public decimal amount { get; set; }
        public string status { get; set; }
        public string errorMessage { get; set; }
        public DateTime? opTime { get; set; }
    }

    /// <summary>补贴发放取数行。</summary>
    public class SubsidyPersonRow
    {
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public string deptName { get; set; }
        public string cardNo { get; set; }
        public string typeNo { get; set; }
        public string typeName { get; set; }
        public int isOnlySubsidy { get; set; }
        public int? cardState { get; set; }
        public decimal? balance { get; set; }
        public decimal? subsidyFund { get; set; }
    }

    /// <summary>支付订单查询行。</summary>
    public class PayOrderRow
    {
        public int idKey { get; set; }
        public string source { get; set; }
        public int? personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public string cardNo { get; set; }
        public string orderId { get; set; }
        public decimal? consumeFund { get; set; }
        public decimal? subsidyFund { get; set; }
        public DateTime? consumeTime { get; set; }
        public int? payState { get; set; }
        public string payType { get; set; }
        public string mocNo { get; set; }
        public string systemNo { get; set; }
        public string recvInfo { get; set; }
        public string barCode { get; set; }
        public string repastNo { get; set; }
        public string wareId { get; set; }
        public int? consumeMode { get; set; }
        public decimal? beforeFund { get; set; }
        public string noteType { get; set; }
        public string noteText { get; set; }
        public string noteUser { get; set; }
        public DateTime? noteTime { get; set; }
    }

    public class PayOrderNoteRow
    {
        public long idKey { get; set; }
        public string orderId { get; set; }
        public int payStateSnapshot { get; set; }
        public string noteType { get; set; }
        public string noteText { get; set; }
        public string opUser { get; set; }
        public DateTime? opTime { get; set; }
    }

    /// <summary>支付订单区间统计。</summary>
    public class PayOrderSummaryRow
    {
        public int orderCount { get; set; }
        public decimal successAmount { get; set; }
        public int failCount { get; set; }
        public int timeoutCount { get; set; }
        public int pendingCount { get; set; }
    }

    /// <summary>帐户密码校验结果。</summary>
    public class FundPwdCheck
    {
        public bool Ok { get; set; }
        public int Remaining { get; set; }
        public DateTime? LockUntil { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// 资金业务公共规则。金额一律 money / 两位小数，接口为十进制字符串。
    /// 卡内与库内余额同步、清补贴条件与 CS 完全一致，见设计文档 3.7。
    /// </summary>
    public static class FundBiz
    {
        public const string SourceWeb = "WEB";
        public const string SourceBatch = "BATCH";

        /// <summary>
        /// 资金类业务「更新卡余额」之后，确认这条 UPDATE 到底有没有落到库里。
        ///
        /// 为什么不用别的方式判断：
        /// 1) 不能用 OUTPUT —— SQL Server 规定目标表上有启用的触发器时，
        ///    DML 语句不能带不带 INTO 的 OUTPUT 子句（ST_Card 正是这种 CS 老表，会直接报 500）；
        /// 2) 不能用 ExecuteNonQuery 的返回值 —— 触发器里的语句会叠加受影响行数（返回 2），
        ///    触发器里写了 SET NOCOUNT ON 还会变成 -1，跟 1 比较必然误报。
        ///
        /// 事务内这一行已被本次 UPDATE 加了排他锁，其它连接改不动，所以回读值一定是本语句写入的值：
        /// 等于预期 → 更新成功；不等 → 状态条件没命中（并发挂失/冻结）或本来就没这行。
        /// </summary>
        public static bool BalanceApplied(SqlSession db, int personId, decimal expected)
        {
            var now = db.Scalar("SELECT Card_Balance FROM dbo.ST_Card WHERE Person_ID = @id",
                SqlSession.P("@id", personId));
            if (now == null) return false;
            var value = Convert.ToDecimal(now, CultureInfo.InvariantCulture);
            return Math.Abs(value - expected) <= 0.005m;
        }

        /// <summary>单笔上限，0 表示不限制。参数键 Card.Fund.MaxAmount，默认 50000。</summary>
        public static decimal MaxAmount(SqlSession db)
        {
            var text = CardBiz.Config(db, "Card.Fund.MaxAmount", "50000");
            decimal value;
            if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out value)) return 50000m;
            return value;
        }

        /// <summary>金额解析：拒绝空、非数字、超过两位小数与非正数。返回 null 表示成功。</summary>
        public static string ParseMoney(string text, bool allowZero, out decimal value)
        {
            value = 0m;
            var raw = (text ?? string.Empty).Trim().Replace(",", string.Empty);
            if (raw.Length == 0) return "金额不能为空";
            decimal parsed;
            if (!decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out parsed))
                return "金额格式不正确";
            if (parsed < 0m) return "金额不能为负数";
            if (!allowZero && parsed == 0m) return "金额必须大于 0";
            if (decimal.Round(parsed, 2) != parsed) return "金额最多保留两位小数";
            if (parsed > 99999999m) return "金额超出允许范围";
            value = parsed;
            return null;
        }

        /// <summary>单笔上限校验。上限为 0 时跳过。</summary>
        public static string CheckMaxAmount(decimal amount, decimal max)
        {
            if (max > 0m && amount > max)
                return "单笔金额不能超过 " + max.ToString("0.00", CultureInfo.InvariantCulture) + " 元";
            return null;
        }

        /// <summary>凭证号：前缀 + 日期 + 四位当日流水（RC 充值、WD 取款、TR 转账、SB 补贴）。</summary>
        public static string VoucherNo(SqlSession db, string prefix)
        {
            var day = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var head = prefix + day;
            var used = db.ScalarInt(
                "SELECT COUNT(1) FROM dbo.BS_FundLog WHERE Voucher_No LIKE @like",
                SqlSession.P("@like", head + "%"));
            for (var i = used + 1; i <= used + 200; i++)
            {
                var candidate = head + i.ToString("0000", CultureInfo.InvariantCulture);
                var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_FundLog WHERE Voucher_No = @no",
                    SqlSession.P("@no", candidate));
                if (exists == 0) return candidate;
            }
            return head + DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture);
        }

        /// <summary>写资金动作审计，返回主键。</summary>
        public static long WriteLog(SqlSession db, FundLogEntry entry)
        {
            var value = db.Scalar(@"
INSERT INTO dbo.BS_FundLog
    (Person_ID, Card_No, Op_Type, Amount, Before_Balance, After_Balance,
     Before_Small, After_Small, Before_Subsidy, After_Subsidy,
     Voucher_No, Request_No, Source, Op_User, Client_IP, Remark, Ext1, Ext2)
OUTPUT INSERTED.ID_KEY
VALUES
    (@personId, @cardNo, @opType, @amount, @before, @after,
     @beforeSmall, @afterSmall, @beforeSubsidy, @afterSubsidy,
     @voucher, @requestNo, @source, @opUser, @ip, @remark, @ext1, @ext2)",
                SqlSession.P("@personId", entry.PersonId),
                SqlSession.P("@cardNo", CardBiz.Cut(entry.CardNo, 12)),
                SqlSession.P("@opType", entry.OpType),
                SqlSession.P("@amount", entry.Amount),
                SqlSession.P("@before", entry.BeforeBalance),
                SqlSession.P("@after", entry.AfterBalance),
                SqlSession.P("@beforeSmall", entry.BeforeSmall),
                SqlSession.P("@afterSmall", entry.AfterSmall),
                SqlSession.P("@beforeSubsidy", entry.BeforeSubsidy),
                SqlSession.P("@afterSubsidy", entry.AfterSubsidy),
                SqlSession.P("@voucher", CardBiz.Cut(entry.VoucherNo, 30)),
                SqlSession.P("@requestNo", CardBiz.Cut(string.IsNullOrWhiteSpace(entry.RequestNo) ? null : entry.RequestNo.Trim(), 40)),
                SqlSession.P("@source", CardBiz.Cut(entry.Source ?? SourceWeb, 20)),
                SqlSession.P("@opUser", CardBiz.Cut(entry.OpUser, 20) ?? string.Empty),
                SqlSession.P("@ip", CardBiz.Cut(entry.ClientIp, 50)),
                SqlSession.P("@remark", CardBiz.Cut(entry.Remark, 200)),
                SqlSession.P("@ext1", CardBiz.Cut(entry.Ext1, 100)),
                SqlSession.P("@ext2", CardBiz.Cut(entry.Ext2, 100)));
            return value == null ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        /// <summary>按请求号查资金动作，用于幂等返回首次结果。</summary>
        public static FundLogRow FindByRequest(SqlSession db, string requestNo)
        {
            if (string.IsNullOrWhiteSpace(requestNo)) return null;
            return db.QuerySingle<FundLogRow>(@"
SELECT ID_KEY         AS idKey,
       Person_ID      AS personId,
       Card_No        AS cardNo,
       Op_Type        AS opType,
       Amount         AS amount,
       Before_Balance AS beforeBalance,
       After_Balance  AS afterBalance,
       Before_Small   AS beforeSmall,
       After_Small    AS afterSmall,
       Before_Subsidy AS beforeSubsidy,
       After_Subsidy  AS afterSubsidy,
       Voucher_No     AS voucherNo,
       Request_No     AS requestNo,
       Op_User        AS opUser,
       Op_Time        AS opTime,
       Remark         AS remark
  FROM dbo.BS_FundLog WHERE Request_No = @no", SqlSession.P("@no", requestNo.Trim()));
        }

        /// <summary>资金上下文：人员 + 卡 + 帐户类别 + 账户信息（全局单记录）+ 扩展锁定原因。</summary>
        public static FundContextRow Context(SqlSession db, int personId)
        {
            return db.QuerySingle<FundContextRow>(@"
SELECT c.Person_ID            AS personId,
       p.Person_No            AS personNo,
       p.Person_Name          AS personName,
       p.Dept_ID              AS deptId,
       d.Dept_No              AS deptNo,
       d.Dept_Name            AS deptName,
       p.Is_Del               AS personIsDel,
       p.Card_No              AS cardNo,
       RTRIM(c.Type_No)       AS typeNo,
       ct.Type_Name           AS typeName,
       CAST(ISNULL(ct.Is_OnlySubsidy, 0) AS INT) AS isOnlySubsidy,
       ISNULL(ct.Min_Balance, 0) AS minBalance,
       ct.Validity            AS validity,
       c.Card_ValidDate       AS validDate,
       c.Card_State           AS cardState,
       ISNULL(c.Card_Balance, 0)       AS balance,
       ISNULL(c.Card_SmallBalance, 0)  AS smallBalance,
       ISNULL(c.Subsidy_Fund, 0)       AS subsidyFund,
       ISNULL(c.IC_Balance, 0)         AS icBalance,
       CASE WHEN LEN(ISNULL(c.Card_Password, '')) > 0 THEN 1 ELSE 0 END AS pwdConfigured,
       ISNULL(ci.SmallAccount_Max, 0)  AS smallAccountMax,
       RTRIM(ci.Card_Type)             AS infoCardType,
       ext.Lock_Reason_Text            AS lockReasonText,
       ext.Last_Op_Time                AS lastOpTime
  FROM dbo.ST_Card c
  INNER JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID
  LEFT  JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
  LEFT  JOIN dbo.ST_CardType ct ON RTRIM(ct.Type_No) = RTRIM(c.Type_No)
  OUTER APPLY (SELECT TOP 1 * FROM dbo.ST_CardInfo ORDER BY Card_Type) ci
  LEFT  JOIN dbo.BS_CardExt ext ON ext.Person_ID = c.Person_ID
 WHERE c.Person_ID = @id", SqlSession.P("@id", personId));
        }

        /// <summary>按帐户类别规则清补贴：只使用补贴的帐户类别（Is_OnlySubsidy = 1）不清。</summary>
        public static int ClearSubsidy(SqlSession db, int personId)
        {
            return db.Exec(@"
UPDATE dbo.ST_Card
   SET Subsidy_Fund = 0, Update_Time = GETDATE()
 WHERE Person_ID = @id
   AND EXISTS (SELECT 1 FROM dbo.ST_CardType AS T
                WHERE RTRIM(T.Type_No) = RTRIM(ST_Card.Type_No)
                  AND ISNULL(T.Is_OnlySubsidy, 0) = 0)",
                SqlSession.P("@id", personId));
        }

        public static int PwdMaxFail(SqlSession db)
        {
            return CardBiz.ConfigInt(db, "Card.Fund.PwdMaxFail", 5);
        }

        public static int PwdLockMinutes(SqlSession db)
        {
            return CardBiz.ConfigInt(db, "Card.Fund.PwdLockMinutes", 10);
        }

        /// <summary>帐户密码校验：与 CS 相同的加密比较；失败计数与锁定写 BS_CardExt，不修改 ST_Card。</summary>
        public static FundPwdCheck VerifyPassword(SqlSession db, int personId, string plain)
        {
            var check = new FundPwdCheck();

            var locked = CardBiz.PasswordLockedUntil(db, personId);
            if (locked != null)
            {
                check.Remaining = 0;
                check.LockUntil = locked;
                check.Message = "帐户密码已锁定，请在 " + locked.Value.ToString("HH:mm", CultureInfo.InvariantCulture) + " 后重试";
                return check;
            }

            if (string.IsNullOrWhiteSpace(plain))
            {
                check.Message = "请输入帐户密码";
                return check;
            }

            var stored = db.Scalar("SELECT Card_Password FROM dbo.ST_Card WHERE Person_ID = @id",
                SqlSession.P("@id", personId)) as string;
            if (string.IsNullOrWhiteSpace(stored))
            {
                check.Message = "该卡尚未设置帐户密码，请先在个人账户中设置";
                return check;
            }

            if (CardCrypto.PasswordEquals(stored, plain))
            {
                CardBiz.PasswordPassed(db, personId);
                check.Ok = true;
                check.Remaining = PwdMaxFail(db);
                return check;
            }

            var maxFail = PwdMaxFail(db);
            int failCount;
            DateTime? lockUntil;
            CardBiz.PasswordFailed(db, personId, maxFail, PwdLockMinutes(db), out failCount, out lockUntil);
            check.LockUntil = lockUntil;
            check.Remaining = Math.Max(0, maxFail - failCount);
            check.Message = lockUntil != null
                ? "帐户密码错误次数过多，已锁定至 " + lockUntil.Value.ToString("HH:mm", CultureInfo.InvariantCulture)
                : "帐户密码错误，还可尝试 " + check.Remaining + " 次";
            return check;
        }

        /// <summary>支付状态文案，与 CS 下拉一致。</summary>
        public static string PayStateText(int? state)
        {
            switch (state)
            {
                case 0: return "待提交";
                case 1: return "成功";
                case 2: return "失败";
                case 3: return "待对账";
                default: return "未知";
            }
        }

        /// <summary>对账标记类型文案。</summary>
        public static string NoteTypeText(string type)
        {
            switch ((type ?? string.Empty).ToUpperInvariant())
            {
                case "CHECKED": return "已核对";
                case "REPOSTED": return "已补记";
                case "SUSPECT": return "疑似丢单";
                default: return type ?? "-";
            }
        }

        /// <summary>补贴批次状态文案。</summary>
        public static string BatchStatusText(string status)
        {
            switch ((status ?? string.Empty).ToUpperInvariant())
            {
                case "DRAFT": return "已生成名单";
                case "RUNNING": return "执行中";
                case "DONE": return "已完成";
                case "PARTIAL": return "部分成功";
                case "FAILED": return "全部失败";
                case "REVERSED": return "已冲正";
                default: return status ?? "-";
            }
        }

        /// <summary>把集合拼成 IN 子句的整数列表；空集合返回 NULL 表达式。</summary>
        public static string IntIn(IEnumerable<int> values, string parameterPrefix, List<SqlParameter> parameters)
        {
            var list = values.Where(v => v > 0).Distinct().ToList();
            if (list.Count == 0) return "NULL";
            var names = new List<string>();
            for (var i = 0; i < list.Count; i++)
            {
                var name = "@" + parameterPrefix + i.ToString(CultureInfo.InvariantCulture);
                names.Add(name);
                parameters.Add(SqlSession.P(name, list[i]));
            }
            return string.Join(",", names);
        }

        /// <summary>把集合拼成 IN 子句的字符串列表；空集合返回 NULL 表达式。</summary>
        public static string TextIn(IEnumerable<string> values, string parameterPrefix, List<SqlParameter> parameters)
        {
            var list = values.Select(v => (v ?? string.Empty).Trim()).Where(v => v.Length > 0).Distinct().ToList();
            if (list.Count == 0) return "NULL";
            var names = new List<string>();
            for (var i = 0; i < list.Count; i++)
            {
                var name = "@" + parameterPrefix + i.ToString(CultureInfo.InvariantCulture);
                names.Add(name);
                parameters.Add(SqlSession.P(name, list[i]));
            }
            return string.Join(",", names);
        }
    }
}
