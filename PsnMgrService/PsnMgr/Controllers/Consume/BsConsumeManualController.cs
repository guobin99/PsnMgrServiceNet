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
    /// 手工补消费（文档第六章，菜单 900223）。与 CS 的 fnSaveEdit 有意不同：
    /// CS 直接改原流水金额，BS 新增一条补录流水（Data_Type=1 手工补消费、BS_Biz_Type=2）并可撤销，
    /// 目的是可审计、可撤销、可对账；参数 Consume.Manual.SeparateRow 可关闭独立成行（Q05）。
    /// Data_Type 按 CS 权威语义：1=手工补消费（uSession.pas），撤销补录同为补消费类，用负金额冲销。
    /// </summary>
    [RoutePrefix("api/consume/manual")]
    public class ConsumeManualController : BsConsumeControllerBase
    {
        private static string CurrentUser { get { return BsIdentity.CurrentUserNo(); } }

        /// <summary>GET api/consume/manual/options：人员、餐别、机号、商品四组联动选项（一次返回，避免前端串行四次）。</summary>
        [HttpGet]
        [Route("options")]
        [BsRequire("consume:manual:view")]
        public IHttpActionResult Options(string keyword = null, string wareKeyword = null, int? personId = null, string areaNo = null)
        {
            var db = SqlAccess.Open();
            try
            {
                var key = ConsumeBiz.Trim(keyword);
                var persons = db.Query<ConsumeManualPersonRow>(@"
    SELECT TOP 20 p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName, p.Dept_ID AS deptId,
           d.Dept_Name AS deptName, p.Card_No AS cardNo, c.Type_No AS typeNo,
           ISNULL(c.Card_Balance, 0) AS cardBalance, ISNULL(c.Card_SmallBalance, 0) AS smallBalance,
           ISNULL(c.Card_State, 0) AS cardState
      FROM dbo.ST_Person p
      LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
      LEFT JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID
     WHERE ISNULL(p.Is_Del, 0) = 0
       AND (@key = '' OR p.Person_No LIKE @like OR p.Person_Name LIKE @like OR p.Card_No LIKE @like)
     ORDER BY p.Person_No",
                    SqlSession.P("@key", key), SqlSession.P("@like", "%" + key + "%"));

                var repasts = db.Query<ConsumeManualRepastRow>(@"
    SELECT Repast_No AS repastNo, Repast_Name AS repastName, Bgn_Time AS bgnTime, End_Time AS endTime, ISNULL(Price, 0) AS price
      FROM dbo.SF_Repast ORDER BY Repast_No");

                // 人员→食堂 的对应关系在 CS 库中不存在（ST_Department 无 Area_No），
                // 因此机号按全部 SF 终端返回，areaNo 只在调用方显式传入时用于过滤。
                var mocs = db.Query<ConsumeManualMocRow>(@"
    SELECT m.MOC_No AS mocNo, m.MOC_Name AS mocName, m.Area_No AS areaNo, a.Area_Name AS areaName,
           ISNULL(m.Limit_Fund, 99999) AS limitFund, 0 AS unusedMode
      FROM dbo.ST_MOC m
      LEFT JOIN dbo.XF_Area a ON a.Area_No = m.Area_No
     WHERE m.System_No = 'SF'
       AND (@area = '' OR m.Area_No = @area)
     ORDER BY LEN(m.MOC_No), m.MOC_No",
                    SqlSession.P("@area", ConsumeBiz.Trim(areaNo)));

                // 商品搜索独立用 wareKeyword：人员搜索的 keyword 不能连带过滤商品，否则选人/读卡后商品下拉会空
                var wareKey = ConsumeBiz.Trim(wareKeyword);
                var wares = db.Query<ConsumeManualWareRow>(@"
    SELECT TOP 200 w.Ware_ID AS wareId, w.Ware_No AS wareNo, w.Ware_Name AS wareName,
           ISNULL(w.Ware_Price, 0) AS warePrice, w.Ware_Unit AS wareUnit, w.System_No AS systemNo
      FROM dbo.XF_WareInfo w
     WHERE (@wareKey = '' OR w.Ware_No LIKE @wareLike OR w.Ware_Name LIKE @wareLike)
     ORDER BY w.System_No, w.Ware_No",
                    SqlSession.P("@wareKey", wareKey), SqlSession.P("@wareLike", "%" + wareKey + "%"));

                ConsumeManualPersonRow person = null;
                if (personId.HasValue)
                    person = db.QuerySingle<ConsumeManualPersonRow>(@"
    SELECT p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName, p.Dept_ID AS deptId,
           d.Dept_Name AS deptName, p.Card_No AS cardNo, c.Type_No AS typeNo,
           ISNULL(c.Card_Balance, 0) AS cardBalance, ISNULL(c.Card_SmallBalance, 0) AS smallBalance,
           ISNULL(c.Card_State, 0) AS cardState
      FROM dbo.ST_Person p
      LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
      LEFT JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID
     WHERE p.Person_ID = @id", SqlSession.P("@id", personId.Value));

                // 卡类型（IC / ID）供前端标注并提示需写卡，判定口径与后端 ConsumeCardWrite.IsIcCard 一致
                var globalIc = CardBiz.IsIcCardType(CardBiz.CardInfoCardType(db));
                foreach (var item in persons) item.isIcCard = CardBiz.IsIcCardType(item.typeNo) || globalIc;
                if (person != null) person.isIcCard = CardBiz.IsIcCardType(person.typeNo) || globalIc;

                return BsApi.Ok(new
                {
                    persons,
                    repasts,
                    mocs,
                    wares,
                    person,
                    defaultRepastNo = DefaultRepast(db),
                    settleDate = ConsumeBiz.SettleDate(db),
                    warnBalance = 20m,
                    separateRow = ConsumeBiz.ParamBool(db, "Consume.Manual.SeparateRow", true),
                });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>GET api/consume/manual/preview：补录预览（扣减、补录后余额、是否低于预警、是否疑似重复）。</summary>
        [HttpGet]
        [Route("preview")]
        [BsRequire("consume:manual:view")]
        public IHttpActionResult Preview([FromUri] ConsumeManualRequest request)
        {
            request = request ?? new ConsumeManualRequest();
            var db = SqlAccess.Open();
            try
            {
                var error = Build(db, request, out var card, out var fund, out var mocLimit, out var repastName, out var repastNo, out var wareName, out var dup);
                if (error != null) return error;

                var after = card.cardBalance - fund;
                var warn = ConsumeBiz.ParamDecimal(db, "Consume.Manual.WarnBalance", 20m);
                var isIc = ConsumeCardWrite.IsIcCard(db, card);
                // 写卡应写入的卡内余额：IC 卡取库内 IC_Balance（上次交易后卡内余额）扣减本次金额
                var writeBalance = isIc ? (card.icBalance ?? card.cardBalance) - fund : after;
                return BsApi.Ok(new
                {
                    personId = card.personId,
                    personNo = card.personNo,
                    personName = card.personName,
                    cardNo = ConsumeBiz.MaskCardNo(card.cardNo),
                    cardNoFull = card.cardNo,
                    isIcCard = isIc,
                    // 手工补消费：IC 卡强制写卡（不跟随 Card.Fund.RequireCardWritten 参数）
                    requireCardWrite = isIc,
                    icBalance = card.icBalance,
                    writeBalance,
                    cardBalance = card.cardBalance,
                    balanceAfter = after,
                    fund,
                    smallDeduct = 0m,
                    mocLimit,
                    repastNo,
                    repastName,
                    wareName,
                    belowWarn = after < warn,
                    warnBalance = warn,
                    duplicate = dup,
                    duplicateHint = dup ? "该人员 1 分钟内有同金额补录，确认不是重复操作再提交" : null,
                });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>POST api/consume/manual：提交补录（流 + 明细 + 余额 + 留痕，同一事务）。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("consume:manual:create")]
        public IHttpActionResult Submit(ConsumeManualRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");

            var db = SqlAccess.Open();
            var traceId = ConsumeBiz.TraceId();
            try
            {
                var hit = ConsumeBizLog.FindSuccess(db, traceId, ConsumeBizLog.OpManual);
                if (hit != null)
                    return BsApi.Ok(new { idKey = hit.targetId, traceId, idempotent = true, message = "该请求已处理，返回上次结果" });

                var error = Build(db, request, out var card, out var fund, out _, out var repastName, out var repastNo, out var wareName, out var dup);
                if (error != null) return error;
                if (dup && request.duplicateConfirmed != true)
                    return BsApi.Fail((HttpStatusCode)409, "40905", "疑似重复补录，请确认后再提交");

                // IC 卡强制写卡：必须先写物理卡且卡号匹配，才允许记账（与充值/取款/纠错同口径）
                if (!ConsumeCardWrite.CheckForceIc(db, card, request.cardWritten == true, request.writeCardNo, out var cwCode, out var cwMsg))
                    return BsApi.Fail((HttpStatusCode)422, cwCode, cwMsg);

                // 原因类型/说明的合法性已由 Build 校验（preview 与 submit 同口径）
                var reasonType = request.reasonType ?? 0;
                var reasonName = ConsumeManualReason.Name(reasonType) ?? "其他";
                var reason = ConsumeBiz.Trim(request.reason);

                var mode = request.consumeMode ?? 3;
                var consumeTime = request.consumeTime ?? DateTime.Now;
                var copy = Math.Max(0, request.consumeCopy ?? 0);
                var timeLen = Math.Max(0, request.consumeTimeLen ?? 0);
                var capacity = Math.Max(0, request.consumeCapacity ?? 0);
                if (mode == 1 || mode == 2)
                {
                    if (copy <= 0) copy = 1;
                }

                db.Begin();
                try
                {
                    // 行锁：先拿卡行，避免并发读到旧余额算出错误差额（文档 3.4）
                    var locked = ConsumeCard.Lock(db, card.personId);
                    if (locked == null)
                    {
                        db.Rollback();
                        return BsApi.Fail((HttpStatusCode)409, "40903", "卡账户不存在，请先在卡务中心开户");
                    }
                    if (locked.cardBalance - fund < 0 && !AllowOverdraft(db, locked.typeNo))
                    {
                        db.Rollback();
                        return BsApi.Fail((HttpStatusCode)409, "40905", $"补录后余额将为负（当前 {locked.cardBalance:0.00} 元），不允许补录");
                    }

                    // 字段口径：Before_Fund=本条流水消费金额；Card_Balance=消费后卡上余额（IC 取 IC_Balance-fund，ID 取库余额）；DB_Balance=消费后库余额
                    var dbBalanceAfter = locked.cardBalance - fund;
                    var cardBalanceAfter = ConsumeCardWrite.IsIcCard(db, locked) ? (locked.icBalance ?? 0m) - fund : dbBalanceAfter;
                    db.Exec(@"
    INSERT INTO dbo.XF_Consume
          (Person_ID, System_No, Consume_Mode, Consume_Time, Consume_Fund, Before_Fund,
           Consume_Copy, Consume_TimeLen, Consume_Capacity, Repast_No, Ware_ID, MOC_No, COM_No,
           Card_Balance, DB_Balance, Card_SmallAccount, Data_Type, Remark, BS_Biz_Type, BS_Op_User)
    VALUES (@person, @system, @mode, @time, @fund, @fund,
            @copy, @timeLen, @capacity, @repast, @ware, @moc, NULL,
            @cardBalanceAfter, @dbBalanceAfter, 0, 1, @remark, 2, @user)",
                        SqlSession.P("@person", locked.personId),
                        SqlSession.P("@system", ConsumeBiz.Trim(request.systemNo).Length == 0 ? "SF" : ConsumeBiz.Trim(request.systemNo)),
                        SqlSession.P("@mode", mode),
                        SqlSession.P("@time", consumeTime),
                        SqlSession.P("@fund", fund),
                        SqlSession.P("@cardBalanceAfter", cardBalanceAfter),
                        SqlSession.P("@dbBalanceAfter", dbBalanceAfter),
                        SqlSession.P("@copy", copy),
                        SqlSession.P("@timeLen", timeLen),
                        SqlSession.P("@capacity", capacity),
                        SqlSession.P("@repast", ConsumeBiz.Cut(repastNo, 3)),
                        SqlSession.P("@ware", request.wareId),
                        SqlSession.P("@moc", ConsumeBiz.Cut(request.mocNo, 6)),
                        SqlSession.P("@remark", ConsumeBiz.Cut(reasonName, 20)),
                        SqlSession.P("@user", ConsumeBiz.Cut(CurrentUser, 20)));

                    var idKey = db.ScalarInt("SELECT CAST(SCOPE_IDENTITY() AS BIGINT)");

                    // 明细：记份/键值模式必须带商品；金额模式写一条金额明细，
                    // 保证“主记录金额 = 明细金额之和”这条不变式在两种模式下都成立（文档 6.2）
                    db.Exec(@"
    INSERT INTO dbo.XF_ConsumeDetail (order_no, person_id, consume_time, moc_no, ware_id, ware_copies,
                                      ware_before_price, ware_price, ware_funds, remark, BS_Row_Type)
    VALUES (@order, @person, @time, @moc, @ware, @copies, @price, @price, @fund, @remark, 2)",
                        SqlSession.P("@order", "BS:" + idKey.ToString(CultureInfo.InvariantCulture)),
                        SqlSession.P("@person", locked.personId),
                        SqlSession.P("@time", consumeTime),
                        SqlSession.P("@moc", ConsumeBiz.Cut(request.mocNo, 6)),
                        SqlSession.P("@ware", request.wareId),
                        SqlSession.P("@copies", mode == 1 || mode == 2 ? copy : 1),
                        SqlSession.P("@price", request.warePrice ?? fund),
                        SqlSession.P("@fund", fund),
                        SqlSession.P("@remark", "手工补消费"));

                    ConsumeCard.Adjust(db, locked.personId, -fund, 0m);
                    var after = db.Scalar("SELECT ISNULL(Card_Balance, 0) FROM dbo.ST_Card WHERE Person_ID = @p", SqlSession.P("@p", locked.personId));

                    ConsumeBizLog.Write(db, traceId, ConsumeBizLog.OpManual, "XF_Consume", idKey,
                        before: new { cardBalance = locked.cardBalance, smallBalance = locked.smallBalance },
                        after: new
                        {
                            idKey, fund, cardBalance = after, mode, consumeTime, repastNo = repastNo,
                            mocNo = request.mocNo, wareId = request.wareId, reasonType, reasonName, reason,
                            duplicateConfirmed = dup && request.duplicateConfirmed == true,
                            cardWritten = request.cardWritten == true, writeCardNo = request.writeCardNo,
                        },
                        fundDelta: -fund, balanceAfter: after == null ? null : (decimal?)Convert.ToDecimal(after, CultureInfo.InvariantCulture),
                        operatorNo: CurrentUser, remark: reasonName);

                    db.Commit();

                    return BsApi.Ok(new
                    {
                        idKey,
                        fund,
                        cardBalance = after,
                        smallBalance = locked.smallBalance,
                        traceId,
                        message = $"已为 {card.personName} 补记 {fund:0.00} 元",
                    });
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    ConsumeBizLog.Write(db, traceId, ConsumeBizLog.OpManual, "XF_Consume", null,
                        success: false, errorCode: "50001", errorMsg: ex.Message, operatorNo: CurrentUser, remark: "补录失败");
                    return BsApi.ServerError("补录失败，数据库已回滚：" + ex.Message);
                }
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>GET api/consume/manual/records：补录历史（默认近 30 天，含已撤销标记）。</summary>
        [HttpGet]
        [Route("records")]
        [BsRequire("consume:manual:view")]
        public IHttpActionResult Records(int? personId = null, DateTime? beginTime = null, DateTime? endTime = null,
            string opUser = null, int page = 1, int pageSize = 50)
        {
            var db = SqlAccess.Open();
            try
            {
                var begin = beginTime ?? DateTime.Today.AddDays(-30);
                var end = endTime ?? DateTime.Now;
                if (begin > end) return BsApi.BadRequest("起始时间不能晚于结束时间");

                var where = @" WHERE c.BS_Biz_Type = 2 AND c.Consume_Time >= @begin AND c.Consume_Time <= @end2";
                var parameters = new List<System.Data.SqlClient.SqlParameter>
                {
                    SqlSession.P("@begin", begin),
                    SqlSession.P("@end2", end.TimeOfDay == TimeSpan.Zero ? end.Date.AddDays(1).AddSeconds(-1) : end),
                };
                if (personId.HasValue)
                {
                    where += " AND c.Person_ID = @person";
                    parameters.Add(SqlSession.P("@person", personId.Value));
                }
                if (!string.IsNullOrWhiteSpace(opUser))
                {
                    where += " AND c.BS_Op_User = @op";
                    parameters.Add(SqlSession.P("@op", ConsumeBiz.Trim(opUser)));
                }

                var pageSizeValue = ConsumeBiz.ClampPageSize(pageSize);
                var pageValue = ConsumeBiz.ClampPage(page);
                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_Consume c" + where, parameters.ToArray());
                // SQL Server 2008 R2 不支持 OFFSET/FETCH，改用 ROW_NUMBER 派生表分页；排序用内层别名（兼容级别 90）
                var rows = db.Query<ConsumeFlowRow>(
                    "SELECT * FROM (SELECT q.*, ROW_NUMBER() OVER (ORDER BY q.consumeTime DESC, q.idKey DESC) AS __rn FROM (" +
                    ConsumeFlow.SelectSql + where + @") q) t WHERE t.__rn BETWEEN @skip + 1 AND @skip + @take",
                    parameters.Concat(new[]
                    {
                        SqlSession.P("@skip", (pageValue - 1) * pageSizeValue),
                        SqlSession.P("@take", pageSizeValue),
                    }).ToArray());

                // 已撤销：留痕表里存在 targeting 原记录、Op_Type=2、Remark 为“撤销补录”的成功记录
                var revoked = db.Query<ConsumeCodeRow>(@"
    SELECT DISTINCT CONVERT(varchar(20), Target_ID) AS code
      FROM dbo.BS_BizOpLog
     WHERE Op_Type = 2 AND Result = 1 AND Remark = N'撤销补录' AND Target_ID IS NOT NULL").Select(row => ConsumeBiz.Trim(row.code)).ToHashSet();

                var items = rows.Select(row =>
                {
                    var key = row.idKey.ToString(CultureInfo.InvariantCulture);
                    var isRevoked = revoked.Contains(key);
                    return new { row, revoked = isRevoked, canRevoke = row.consumeFund > 0 && !isRevoked };
                }).ToList();

                return BsApi.Ok(new { total, page = pageValue, pageSize = pageSizeValue, items, settleDate = ConsumeBiz.SettleDate(db) });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>GET api/consume/manual/{idKey}/revoke-preview：撤销补录预览（是否 IC 卡、应写卡余额）。</summary>
        [HttpGet]
        [Route("{idKey:long}/revoke-preview")]
        [BsRequire("consume:manual:view")]
        public IHttpActionResult RevokePreview(long idKey)
        {
            var db = SqlAccess.Open();
            try
            {
                ConsumeFlowRow row;
                IHttpActionResult error;
                if (!LoadRevocable(db, idKey, out row, out error)) return error;

                var card = ConsumeCard.Get(db, row.personId);
                if (card == null) return BsApi.Fail((HttpStatusCode)409, "40903", "卡账户不存在，无法撤销");

                var refund = row.consumeFund;
                var after = card.cardBalance + refund;
                var isIc = ConsumeCardWrite.IsIcCard(db, card);
                var writeBalance = isIc ? (card.icBalance ?? card.cardBalance) + refund : after;
                return BsApi.Ok(new
                {
                    idKey,
                    personId = card.personId,
                    personNo = card.personNo,
                    personName = card.personName,
                    cardNo = ConsumeBiz.MaskCardNo(card.cardNo),
                    cardNoFull = card.cardNo,
                    consumeTime = row.consumeTime,
                    consumeFund = row.consumeFund,
                    refundFund = refund,
                    cardBalance = card.cardBalance,
                    balanceAfter = after,
                    isIcCard = isIc,
                    // 手工补消费撤销：IC 卡强制写卡（不跟随 Card.Fund.RequireCardWritten 参数）
                    requireCardWrite = isIc,
                    icBalance = card.icBalance,
                    writeBalance,
                });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>POST api/consume/manual/{idKey}/revoke：撤销补录（写负数记录、加回余额、留痕）。</summary>
        [HttpPost]
        [Route("{idKey:long}/revoke")]
        [BsRequire("consume:manual:create")]
        public IHttpActionResult Revoke(long idKey, ConsumeManualRevokeRequest request)
        {
            var db = SqlAccess.Open();
            var traceId = ConsumeBiz.TraceId();
            try
            {
                var hit = ConsumeBizLog.FindSuccess(db, traceId, ConsumeBizLog.OpManual);
                if (hit != null) return BsApi.Ok(new { idKey, traceId, idempotent = true, message = "该请求已处理" });

                ConsumeFlowRow row;
                IHttpActionResult loadError;
                if (!LoadRevocable(db, idKey, out row, out loadError)) return loadError;

                // IC 卡强制写卡：必须先写物理卡且卡号匹配，才允许撤销冲回
                var previewCard = ConsumeCard.Get(db, row.personId);
                if (previewCard == null) return BsApi.Fail((HttpStatusCode)409, "40903", "卡账户不存在，无法撤销");
                if (!ConsumeCardWrite.CheckForceIc(db, previewCard, request != null && request.cardWritten == true,
                        request == null ? null : request.writeCardNo, out var cwCode, out var cwMsg))
                    return BsApi.Fail((HttpStatusCode)422, cwCode, cwMsg);

                db.Begin();
                try
                {
                    var card = ConsumeCard.Lock(db, row.personId);
                    if (card == null)
                    {
                        db.Rollback();
                        return BsApi.Fail((HttpStatusCode)409, "40903", "卡账户不存在，无法撤销");
                    }

                    // 字段口径：Before_Fund=本条流水消费金额（冲销为负）；Card_Balance=回退后卡上余额（IC 取 IC_Balance+refund，ID 取库余额）；DB_Balance=回退后库余额
                    var dbBalanceAfter = card.cardBalance + row.consumeFund;
                    var cardBalanceAfter = ConsumeCardWrite.IsIcCard(db, card) ? (card.icBalance ?? 0m) + row.consumeFund : dbBalanceAfter;
                    db.Exec(@"
    INSERT INTO dbo.XF_Consume
          (Person_ID, System_No, Consume_Mode, Consume_Time, Consume_Fund, Before_Fund,
           Consume_Copy, Consume_TimeLen, Consume_Capacity, Repast_No, Ware_ID, MOC_No, COM_No,
           Card_Balance, DB_Balance, Card_SmallAccount, Data_Type, Remark, BS_Biz_Type, BS_Op_User)
    VALUES (@person, @system, @mode, GETDATE(), -@fund, -@fund,
            0, 0, 0, @repast, @ware, @moc, NULL,
            @cardBalanceAfter, @dbBalanceAfter, 0, 1, N'撤销补录', 2, @user)",
                        SqlSession.P("@person", row.personId),
                        SqlSession.P("@system", row.systemNo ?? "SF"),
                        SqlSession.P("@mode", row.consumeMode),
                        SqlSession.P("@fund", row.consumeFund),
                        SqlSession.P("@cardBalanceAfter", cardBalanceAfter),
                        SqlSession.P("@dbBalanceAfter", dbBalanceAfter),
                        SqlSession.P("@repast", row.repastNo),
                        SqlSession.P("@ware", row.wareId),
                        SqlSession.P("@moc", row.mocNo),
                        SqlSession.P("@user", ConsumeBiz.Cut(CurrentUser, 20)));

                    var revokeId = db.ScalarInt("SELECT CAST(SCOPE_IDENTITY() AS BIGINT)");
                    ConsumeCard.Adjust(db, row.personId, row.consumeFund, 0m);
                    var after = db.Scalar("SELECT ISNULL(Card_Balance, 0) FROM dbo.ST_Card WHERE Person_ID = @p", SqlSession.P("@p", row.personId));

                    ConsumeBizLog.Write(db, traceId, ConsumeBizLog.OpManual, "XF_Consume", idKey,
                        before: new { idKey, consumeFund = row.consumeFund, cardBalance = card.cardBalance },
                        after: new { newId = revokeId, refundFund = row.consumeFund, cardBalance = after, cardWritten = request != null && request.cardWritten == true, writeCardNo = request == null ? null : request.writeCardNo },
                        fundDelta: row.consumeFund, balanceAfter: after == null ? null : (decimal?)Convert.ToDecimal(after, CultureInfo.InvariantCulture),
                        operatorNo: CurrentUser, remark: "撤销补录");

                    // 留痕 Remark 同时作为“已撤销”的唯一标记（Remark 列 varchar(20)，放不下 id）
                    db.Commit();
                    return BsApi.Ok(new { idKey, revokeId, refundFund = row.consumeFund, cardBalance = after, traceId, message = "已撤销补录并加回余额" });
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    ConsumeBizLog.Write(db, traceId, ConsumeBizLog.OpManual, "XF_Consume", idKey,
                        success: false, errorCode: "50001", errorMsg: ex.Message, operatorNo: CurrentUser, remark: "撤销补录失败");
                    return BsApi.ServerError("撤销失败，数据库已回滚：" + ex.Message);
                }
            }
            finally
            {
                db.Dispose();
            }
        }

        /* ---------------- 内部实现 ---------------- */

        /// <summary>撤销前置校验：记录存在、属于手工补录、金额为正、尚未撤销。preview 与 submit 共用。</summary>
        private static bool LoadRevocable(SqlSession db, long idKey, out ConsumeFlowRow row, out IHttpActionResult error)
        {
            row = db.QuerySingle<ConsumeFlowRow>(ConsumeFlow.SelectSql + " WHERE c.ID_KEY = @id", SqlSession.P("@id", idKey));
            if (row == null) { error = BsApi.NotFound("补录记录不存在"); return false; }
            if (row.bizType != 2) { error = BsApi.Fail((HttpStatusCode)409, "40906", "只有手工补录取的记录可以撤销"); return false; }
            if (row.consumeFund <= 0) { error = BsApi.BadRequest("该记录不是补录流水"); return false; }

            var already = db.ScalarInt(@"SELECT COUNT(1) FROM dbo.BS_BizOpLog
     WHERE Op_Type = 2 AND Result = 1 AND Remark = N'撤销补录' AND Target_ID = @id", SqlSession.P("@id", idKey));
            if (already > 0) { error = BsApi.Fail((HttpStatusCode)409, "40901", "该补录已撤销，不能重复撤销"); return false; }
            error = null;
            return true;
        }

        /// <summary>补录的公共校验（V0601–V0607）。preview 与 submit 共用，保证两边口径一致。</summary>
        private static IHttpActionResult Build(SqlSession db, ConsumeManualRequest request,
            out ConsumeCardRow card, out decimal fund, out decimal mocLimit, out string repastName, out string repastNo, out string wareName, out bool duplicate)
        {
            card = null; fund = 0m; mocLimit = 99999m; repastName = null; repastNo = null; wareName = null; duplicate = false;

            if (!(request.personId > 0)) return BsApi.BadRequest("请先选择人员");
            fund = request.fund ?? 0m;
            if (fund <= 0) return BsApi.BadRequest("补录金额必须大于 0");
            if (decimal.Round(fund, 2) != fund) return BsApi.BadRequest("补录金额最多两位小数");

            var mode = request.consumeMode ?? 3;
            if (mode != 0 && mode != 1 && mode != 2 && mode != 3 && mode != 4) return BsApi.BadRequest("消费模式非法");
            // 机号/preview/submit 一致：必须选机号（用于限额校验与流水留痕）
            if (ConsumeBiz.Trim(request.mocNo).Length == 0)
                return BsApi.BadRequest("请选择机号");

            // 补记原因与原因说明：preview 与 submit 共用同一校验，避免预览通过、提交才报错
            var reasonType = request.reasonType ?? 0;
            if (ConsumeManualReason.Name(reasonType) == null) return BsApi.BadRequest("请选择补录原因类型");
            var reasonText = ConsumeBiz.Trim(request.reason);
            if (reasonText.Length == 0) return BsApi.BadRequest("请填写补录原因说明");
            if (reasonText.Length > 200) return BsApi.BadRequest("补录原因说明不能超过 200 个字");

            var consumeTime = request.consumeTime ?? DateTime.Now;
            var settleDate = ConsumeBiz.SettleDate(db);
            if (ConsumeBiz.IsSettled(settleDate, consumeTime))
                return BsApi.Fail((HttpStatusCode)409, "40902", $"补录时间不得早于结算日（{settleDate:yyyy-MM-dd}），已结算区间不允许补录");
            if (consumeTime > DateTime.Now.AddMinutes(5))
                return BsApi.BadRequest("补录时间不能晚于当前时间");

            card = ConsumeCard.Get(db, request.personId.Value);
            if (card == null) return BsApi.Fail((HttpStatusCode)409, "40903", "该人员没有卡账户，请先在卡务中心开户");
            if ((card.cardState ?? 0) != 0) return BsApi.Fail((HttpStatusCode)409, "40903", "卡状态异常（注销/冻结），不能补录");

            if (!string.IsNullOrWhiteSpace(request.mocNo))
            {
                var limit = db.Scalar(@"SELECT TOP 1 ISNULL(Limit_Fund, 99999) FROM dbo.ST_MOC WHERE MOC_No = @moc",
                    SqlSession.P("@moc", ConsumeBiz.Trim(request.mocNo)));
                if (limit != null) mocLimit = Convert.ToDecimal(limit, CultureInfo.InvariantCulture);
                if (fund > mocLimit) return BsApi.BadRequest($"补录金额不得超过该机单笔限额 {mocLimit:0.00} 元");
            }

            // 餐别可不填：不填时按当前时段取默认餐别（与选项接口 defaultRepastNo 同口径）
            repastNo = ConsumeBiz.Trim(request.repastNo);
            if (repastNo.Length == 0) repastNo = DefaultRepast(db);
            if (!string.IsNullOrWhiteSpace(repastNo))
                repastName = db.Scalar("SELECT TOP 1 Repast_Name FROM dbo.SF_Repast WHERE Repast_No = @no",
                    SqlSession.P("@no", repastNo)) as string;

            if (request.wareId.HasValue)
            {
                wareName = db.Scalar("SELECT TOP 1 Ware_Name FROM dbo.XF_WareInfo WHERE Ware_ID = @id",
                    SqlSession.P("@id", request.wareId.Value)) as string;
                if (wareName == null) return BsApi.BadRequest("商品不存在");
            }
            else if (mode == 1 || mode == 2)
            {
                return BsApi.BadRequest("记份/键值模式必须选择商品");
            }

            // V0607：软校验，只在严格模式下作为“需二次确认”的提示
            duplicate = db.ScalarInt(@"SELECT COUNT(1) FROM dbo.XF_Consume
     WHERE Person_ID = @person AND Consume_Fund = @fund AND ABS(DATEDIFF(second, Consume_Time, @time)) <= 60
       AND ISNULL(BS_Biz_Type, 0) = 2 AND Consume_Fund > 0",
                SqlSession.P("@person", request.personId.Value),
                SqlSession.P("@fund", fund),
                SqlSession.P("@time", consumeTime)) > 0;

            return null;
        }

        private static bool AllowOverdraft(SqlSession db, string typeNo)
        {
            if (string.IsNullOrWhiteSpace(typeNo)) return false;
            var min = db.Scalar("SELECT TOP 1 ISNULL(Min_Balance, 0) FROM dbo.ST_CardType WHERE Type_No = @no",
                SqlSession.P("@no", typeNo));
            return min != null && Convert.ToDecimal(min, CultureInfo.InvariantCulture) < 0;
        }

        /// <summary>按当前时间给默认餐别（时间落在哪个时段就取哪个）。</summary>
        private static string DefaultRepast(SqlSession db)
        {
            var now = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
            var no = db.Scalar(@"SELECT TOP 1 Repast_No FROM dbo.SF_Repast WHERE Bgn_Time <= @now AND End_Time >= @now ORDER BY Repast_No",
                SqlSession.P("@now", now)) as string;
            if (!string.IsNullOrWhiteSpace(no)) return no.Trim();
            return db.Scalar("SELECT TOP 1 Repast_No FROM dbo.SF_Repast ORDER BY Repast_No") as string;
        }
    }

    public class ConsumeManualRequest
    {
        public int? personId { get; set; }
        public string systemNo { get; set; }
        public int? consumeMode { get; set; }
        public DateTime? consumeTime { get; set; }
        public decimal? fund { get; set; }
        public int? consumeCopy { get; set; }
        public double? consumeTimeLen { get; set; }
        public double? consumeCapacity { get; set; }
        public string repastNo { get; set; }
        public string mocNo { get; set; }
        public int? wareId { get; set; }
        public decimal? warePrice { get; set; }
        public int? reasonType { get; set; }
        public string reason { get; set; }
        public bool? duplicateConfirmed { get; set; }
        /// <summary>IC 卡是否已写物理卡（手工补消费 IC 卡强制写卡）。</summary>
        public bool? cardWritten { get; set; }
        /// <summary>写卡时读到的真实卡号（防拿错卡）。</summary>
        public string writeCardNo { get; set; }
    }

    public class ConsumeManualRevokeRequest
    {
        /// <summary>IC 卡是否已写物理卡（撤销补录加回余额后写卡）。</summary>
        public bool? cardWritten { get; set; }
        /// <summary>写卡时读到的真实卡号（防拿错卡）。</summary>
        public string writeCardNo { get; set; }
    }

    public class ConsumeManualPersonRow
    {
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public int? deptId { get; set; }
        public string deptName { get; set; }
        public string cardNo { get; set; }
        public string typeNo { get; set; }
        public decimal cardBalance { get; set; }
        public decimal? smallBalance { get; set; }
        public int? cardState { get; set; }
        /// <summary>是否 IC 卡（选项列表展示与“需写卡”提示用，非数据库列）。</summary>
        public bool isIcCard { get; set; }
    }

    public class ConsumeManualRepastRow
    {
        public string repastNo { get; set; } = string.Empty;
        public string repastName { get; set; }
        public string bgnTime { get; set; }
        public string endTime { get; set; }
        public decimal price { get; set; }
    }

    public class ConsumeManualMocRow
    {
        public string mocNo { get; set; } = string.Empty;
        public string mocName { get; set; }
        public string areaNo { get; set; }
        public string areaName { get; set; }
        public decimal limitFund { get; set; }
        public int unusedMode { get; set; }
    }

    public class ConsumeManualWareRow
    {
        public int wareId { get; set; }
        public string wareNo { get; set; }
        public string wareName { get; set; }
        public decimal warePrice { get; set; }
        public string wareUnit { get; set; }
        public string systemNo { get; set; }
    }

    public static class ConsumeManualReason
    {
        public static string Name(int reasonType)
        {
            switch (reasonType)
            {
                case 1: return "终端故障";
                case 2: return "网络中断";
                case 3: return "未刷卡";
                case 4: return "招待餐";
                case 9: return "其他";
                default: return null;
            }
        }
    }

}
