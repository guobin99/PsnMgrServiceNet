using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;

namespace PsnMgr.Bs
{

    /// <summary>
    /// 挂账行（BS_BalanceArrears）。库内余额为负、物理卡无法写入负数时，
    /// 卡写 0、库内保留负值，差额记为挂账，后续充值优先冲抵。
    /// </summary>
    public sealed class BalanceArrearsRow
    {
        public long idKey { get; set; }
        public int personId { get; set; }
        public string cardNo { get; set; }
        public decimal arrearsFund { get; set; }
        public decimal settledFund { get; set; }
        public decimal balanceFund { get; set; }
        public byte status { get; set; }
        public decimal sourceBalance { get; set; }
        public decimal writtenBalance { get; set; }
        public long adjustLogId { get; set; }
        public string reason { get; set; }
        public string remark { get; set; }
        public string opUser { get; set; }
        public DateTime? opTime { get; set; }
        public DateTime? settleTime { get; set; }
    }

    /// <summary>余额校准预览：三方取值（卡内实读 / 库内 / 系统卡上快照）。</summary>
    public sealed class BalanceAdjustPreview
    {
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public string cardNo { get; set; }
        public bool isIcCard { get; set; }
        public bool canWrite { get; set; }
        public string reason { get; set; }
        public decimal cardRead { get; set; }
        public decimal cardBalance { get; set; }
        public decimal icBalance { get; set; }
        public decimal smallBalance { get; set; }
        public decimal writeBalance { get; set; }
        public decimal arrearsFund { get; set; }
        public decimal existingArrears { get; set; }
        public bool needsArrears { get; set; }
        public bool requireWritten { get; set; }

        // 校准基准：CARD_BALANCE=以库为准（默认）/ CARD_READ=以卡为准
        public string basis { get; set; } = "CARD_BALANCE";
        // 以卡为准时：把库内对齐到该值（通常=卡内实读）
        public decimal targetBalance { get; set; }
        // 以卡为准时：库内调整额 = targetBalance - cardBalance
        public decimal adjustAmount { get; set; }
        // 以卡为准时：需一并结清的未结清挂账合计
        public decimal settleArrears { get; set; }
    }

    /// <summary>
    /// 余额校准与挂账支撑。理论余额以 ST_Card.Card_Balance 为唯一基准；
    /// 库内为负时物理卡写 0，差额挂账，后续充值先冲抵挂账。
    /// 与 .NET Framework 版同名同签名，便于两套后端对齐。
    /// </summary>
    public static class BalanceArrearsBiz
    {
        private const string SelectActive = @"
    SELECT ID_KEY AS idKey, Person_ID AS personId, Card_No AS cardNo,
           Arrears_Fund AS arrearsFund, Settled_Fund AS settledFund, Balance_Fund AS balanceFund,
           Status AS status, Source_Balance AS sourceBalance, Written_Balance AS writtenBalance,
           Adjust_Log_ID AS adjustLogId, Reason AS reason, Remark AS remark,
           Op_User AS opUser, Op_Time AS opTime, Settle_Time AS settleTime
      FROM dbo.BS_BalanceArrears";

        /// <summary>某人员未结清挂账列表。</summary>
        public static List<BalanceArrearsRow> Active(SqlSession db, int personId)
        {
            return db.Query<BalanceArrearsRow>(SelectActive + " WHERE Person_ID = @p AND Status = 0 ORDER BY ID_KEY",
                SqlSession.P("@p", personId));
        }

        /// <summary>某人员未结清挂账合计。</summary>
        public static decimal ActiveSum(SqlSession db, int personId)
        {
            var v = db.Scalar("SELECT ISNULL(SUM(Balance_Fund), 0) FROM dbo.BS_BalanceArrears WHERE Person_ID = @p AND Status = 0",
                SqlSession.P("@p", personId));
            return v == null ? 0m : Convert.ToDecimal(v, CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 对账豁免：存在挂账，且「卡内实读 + 未结清挂账 == 库内」时视为已校准。
        /// 用于读卡对账与个人帐户页判断是否仍告警。
        /// </summary>
        public static bool Exempt(SqlSession db, int personId, decimal cardBalance, decimal cardRead)
        {
            var arrears = ActiveSum(db, personId);
            if (arrears <= 0m) return false;
            return Math.Abs((cardRead + arrears) - cardBalance) <= 0.01m;
        }

        /// <summary>按读卡信息生成校准试算，不写库。</summary>
        public static BalanceAdjustPreview Preview(SqlSession db, int personId, string cardNo, decimal cardRead, string basis = null)
        {
            var result = new BalanceAdjustPreview { personId = personId, cardNo = cardNo, cardRead = cardRead };
            result.basis = string.IsNullOrWhiteSpace(basis) ? "CARD_BALANCE" : basis;
            var row = db.QuerySingle<PreviewRow>(@"
    SELECT TOP 1 p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
           RTRIM(ISNULL(p.Card_No, '')) AS cardNo,
           ISNULL(c.Card_Balance, 0) AS cardBalance, ISNULL(c.IC_Balance, 0) AS icBalance,
           ISNULL(c.Card_SmallBalance, 0) AS smallBalance, c.Card_State AS cardState,
           RTRIM(ISNULL(c.Type_No, '')) AS typeNo, ISNULL(ci.Card_Type, '') AS infoCardType,
           ISNULL(p.Is_Del, 0) AS personIsDel
      FROM dbo.ST_Person p
      LEFT JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID
      OUTER APPLY (SELECT TOP 1 RTRIM(Card_Type) AS Card_Type FROM dbo.ST_CardInfo ORDER BY Card_Type) ci
     WHERE p.Person_ID = @p", SqlSession.P("@p", personId));
            if (row == null) return result;

            result.personNo = row.personNo;
            result.personName = row.personName;
            result.cardNo = row.cardNo;
            result.cardBalance = row.cardBalance;
            result.icBalance = row.icBalance;
            result.smallBalance = row.smallBalance;
            result.isIcCard = CardBiz.IsIcCardType(row.typeNo) || CardBiz.IsIcCardType(row.infoCardType);
            result.requireWritten = CardBiz.ConfigInt(db, "Card.Fund.RequireCardWritten", 1) == 1;
            result.existingArrears = ActiveSum(db, personId);

            result.reason = row.personIsDel == 1 ? "人员已注销，不能校准"
                : !result.isIcCard ? "非 IC 卡无卡内余额，无需校准"
                : (row.cardState ?? 0) != 0 ? "卡状态异常，不能校准" : null;
            result.canWrite = result.reason == null;

            if (result.basis == "CARD_READ")
            {
                // 以卡为准：把库内对齐到卡内实读值，库内差额记调整流水；免写卡。
                // 卡内实读必须 > 0（空值/0 视为未读到有效卡，不能以卡为准把库清零）。
                if (cardRead <= 0m)
                {
                    result.reason = "未读到有效的卡内余额，不能以卡为准";
                    result.canWrite = false;
                }
                result.targetBalance = cardRead;
                result.adjustAmount = cardRead - row.cardBalance;
                result.settleArrears = result.existingArrears;
                result.writeBalance = cardRead;
                result.needsArrears = false;
                result.arrearsFund = 0m;
            }
            else
            {
                // 以库为准（默认）：理论余额取 Card_Balance；为负时卡写 0，差额挂账
                result.basis = "CARD_BALANCE";
                result.targetBalance = row.cardBalance;
                result.adjustAmount = 0m;
                result.settleArrears = 0m;
                result.needsArrears = row.cardBalance < 0m;
                result.writeBalance = result.needsArrears ? 0m : row.cardBalance;
                result.arrearsFund = result.needsArrears ? -row.cardBalance : 0m;
            }
            return result;
        }

        /// <summary>
        /// 执行校准：把 IC_Balance 对齐到写卡值（库余额为基准，库余额本身不变）。
        /// 库内为负时建挂账单。调用方需在事务内调用。
        /// </summary>
        public static long Execute(SqlSession db, BalanceAdjustPreview preview, long fundLogId,
            string reason, string userNo, string clientIp, string voucherNo = "")
        {
            var arrearsId = 0L;
            if (preview.basis == "CARD_READ")
            {
                // 以卡为准：库内与 IC 快照同时对齐到卡内实读值；已有挂账一并结清（含流水留痕）
                db.Exec(@"UPDATE dbo.ST_Card SET Card_Balance = @bal, IC_Balance = @bal, Update_Time = GETDATE() WHERE Person_ID = @p",
                    SqlSession.P("@bal", preview.targetBalance), SqlSession.P("@p", preview.personId));

                // 系统平衡表(st_pd_SysBalanceRep)口径：充值+补贴-消费-卡余额-取款-退款-转账=0。
                // 以卡为准把 Card_Balance 由库内值改为卡内实读值后，卡余额项变化了 adjustAmount，
                // 需在取款侧补一笔带符号流水（库内-卡内 = -adjustAmount）抵消，否则平衡表不平。
                // 这是账目校准产生的虚拟流水，不是真实取现，Remark 已注明来源与前后值，便于审计识别。
                var takeAmount = preview.cardBalance - preview.targetBalance; // 库内 - 卡内 = -adjustAmount
                if (Math.Abs(takeAmount) > 0.009m)
                {
                    var takeRemark = "余额校准补账(非取款) 库"
                        + preview.cardBalance.ToString("0.00", CultureInfo.InvariantCulture)
                        + "->卡" + preview.targetBalance.ToString("0.00", CultureInfo.InvariantCulture);
                    db.Exec(@"INSERT INTO dbo.ST_TakeFund (Person_ID, Take_Date, Take_Fund, User_No, Card_Balance, Remark)
                              VALUES (@p, GETDATE(), @amt, @user, @before, @remark)",
                        SqlSession.P("@p", preview.personId),
                        SqlSession.P("@amt", takeAmount),
                        SqlSession.P("@user", CardBiz.Cut(userNo, 20) ?? string.Empty),
                        SqlSession.P("@before", preview.cardBalance),
                        SqlSession.P("@remark", CardBiz.Cut(takeRemark, 50)));
                }

                arrearsId = SettleAll(db, preview.personId, preview.cardNo, fundLogId, voucherNo, userNo, reason);
            }
            else
            {
                // 以库为准：库内不动，仅 IC 快照对齐写卡值；库内为负时建挂账
                db.Exec(@"UPDATE dbo.ST_Card SET IC_Balance = @ic, Update_Time = GETDATE() WHERE Person_ID = @p",
                    SqlSession.P("@ic", preview.writeBalance), SqlSession.P("@p", preview.personId));

                if (preview.needsArrears)
                {
                    var inserted = db.Scalar(@"
    INSERT INTO dbo.BS_BalanceArrears
          (Person_ID, Card_No, Arrears_Fund, Settled_Fund, Balance_Fund, Status,
           Source_Balance, Written_Balance, Adjust_Log_ID, Reason, Remark, Op_User, Op_Time, Client_IP)
    VALUES (@p, @cardNo, @fund, 0, @fund, 0, @source, @written, @logId, @reason, @remark, @user, GETDATE(), @ip);
    SELECT CAST(SCOPE_IDENTITY() AS BIGINT)",
                        SqlSession.P("@p", preview.personId), SqlSession.P("@cardNo", CardBiz.Cut(preview.cardNo, 12)),
                        SqlSession.P("@fund", preview.arrearsFund), SqlSession.P("@source", preview.cardBalance),
                        SqlSession.P("@written", preview.writeBalance), SqlSession.P("@logId", fundLogId),
                        SqlSession.P("@reason", CardBiz.Cut(reason, 20)), SqlSession.P("@remark", null),
                        SqlSession.P("@user", CardBiz.Cut(userNo, 20) ?? string.Empty), SqlSession.P("@ip", CardBiz.Cut(clientIp, 50)));
                    arrearsId = inserted == null ? 0L : Convert.ToInt64(inserted, CultureInfo.InvariantCulture);
                }
            }
            return arrearsId;
        }

        /// <summary>
        /// 以卡为准时结清该人员全部未结清挂账：逐笔把 Balance_Fund 归零、Status=1，
        /// 并以 ARREARS_SETTLE 流水留痕（Ext1=挂账单主键、Ext2=校准流水）。返回的 arrearsId 取最后一笔。
        /// 调用方需在事务内调用。
        /// </summary>
        public static long SettleAll(SqlSession db, int personId, string cardNo, long fundLogId,
            string voucherNo, string userNo, string reason)
        {
            var last = 0L;
            foreach (var item in Active(db, personId))
            {
                db.Exec(@"UPDATE dbo.BS_BalanceArrears
                             SET Settled_Fund = Arrears_Fund, Balance_Fund = 0, Status = 1, Settle_Time = GETDATE()
                           WHERE ID_KEY = @id AND Status = 0",
                    SqlSession.P("@id", item.idKey));
                FundBiz.WriteLog(db, new FundLogEntry
                {
                    PersonId = personId,
                    CardNo = cardNo,
                    OpType = "ARREARS_SETTLE",
                    Amount = item.balanceFund,
                    BeforeBalance = 0m,
                    AfterBalance = 0m,
                    VoucherNo = voucherNo,
                    Source = FundBiz.SourceWeb,
                    OpUser = userNo,
                    Remark = ConsumeCut("以卡为准-挂账结清:" + reason, 50),
                    Ext1 = item.idKey.ToString(CultureInfo.InvariantCulture),
                    Ext2 = fundLogId.ToString(CultureInfo.InvariantCulture),
                });
                last = item.idKey;
            }
            return last;
        }

        private static string ConsumeCut(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Length <= max ? text : text.Substring(0, max);
        }

        /// <summary>
        /// 充值时冲抵挂账：按本次入库金额优先偿还未结清挂账，逐笔核销。
        /// 调用方需在事务内、更新 ST_Card 之后调用。返回本次冲抵合计。
        /// </summary>
        public static decimal SettleOnRecharge(SqlSession db, int personId, decimal rechargeAmount,
            string voucherNo, string userNo)
        {
            var remaining = rechargeAmount;
            var settled = 0m;
            foreach (var item in Active(db, personId))
            {
                if (remaining <= 0m) break;
                var pay = Math.Min(remaining, item.balanceFund);
                if (pay <= 0m) continue;
                var after = item.balanceFund - pay;
                db.Exec(@"UPDATE dbo.BS_BalanceArrears
                             SET Settled_Fund = Settled_Fund + @pay, Balance_Fund = @after,
                                 Status = CASE WHEN @after <= 0 THEN 1 ELSE 0 END,
                                 Settle_Time = CASE WHEN @after <= 0 THEN GETDATE() ELSE NULL END
                           WHERE ID_KEY = @id",
                    SqlSession.P("@pay", pay), SqlSession.P("@after", after), SqlSession.P("@id", item.idKey));

                // 冲抵流水单独留痕，Ext1 记挂账单主键
                FundBiz.WriteLog(db, new FundLogEntry
                {
                    PersonId = personId,
                    CardNo = item.cardNo,
                    OpType = "ARREARS_SETTLE",
                    Amount = pay,
                    VoucherNo = voucherNo,
                    Source = FundBiz.SourceWeb,
                    OpUser = userNo,
                    Remark = "挂账冲抵",
                    Ext1 = item.idKey.ToString(CultureInfo.InvariantCulture),
                });
                settled += pay;
                remaining -= pay;
            }
            return settled;
        }

        /// <summary>
        /// 金额变更类业务（扣款）前置拦截：库内余额为负时不允许继续扣款。
        /// 充值等增加余额的业务不调用本方法，否则挂账永远无法冲抵。
        /// </summary>
        public static string GuardNegative(SqlSession db, int personId)
        {
            var v = db.Scalar("SELECT ISNULL(Card_Balance, 0) FROM dbo.ST_Card WHERE Person_ID = @p",
                SqlSession.P("@p", personId));
            var balance = v == null ? 0m : Convert.ToDecimal(v, CultureInfo.InvariantCulture);
            return balance < 0m
                ? $"库内余额为负（{balance:0.00} 元），请先通过余额校准处理挂账后再办理"
                : null;
        }

        private sealed class PreviewRow
        {
            public int personId { get; set; }
            public string personNo { get; set; }
            public string personName { get; set; }
            public string cardNo { get; set; }
            public decimal cardBalance { get; set; }
            public decimal icBalance { get; set; }
            public decimal smallBalance { get; set; }
            public int? cardState { get; set; }
            public string typeNo { get; set; }
            public string infoCardType { get; set; }
            public int personIsDel { get; set; }
        }
    }

}