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
    /// 个人账户：柜台与客服使用的账户全景页，聚合人员、卡、余额、限额、状态、统一流水与操作留痕。
    /// 只读账户与流水，写操作仅改密；销户、冻结、挂失只做入口跳转，不在此页执行。
    /// </summary>
    [RoutePrefix("api/card/personal")]
    public class BsPersonalController : ApiController
    {
        private static readonly string[] AllFlowTypes = { "SUPPLY", "TAKE", "TRANSFER", "SUBSIDY", "CONSUME", "ALTER", "DELETE" };

        /// <summary>GET api/card/personal：人员账户检索（有账户记录的人员；默认在册，可按 Is_Del 查已注销）。</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("card:personal:view")]
        public IHttpActionResult Search(
            string keyword = null,
            int? deptId = null,
            bool includeChildren = true,
            int? cardState = null,
            string personScope = null,
            int page = 1,
            int pageSize = 20)
        {
            page = CardRules.ClampPage(page);
            pageSize = CardRules.ClampPageSize(pageSize, 20);
            if (pageSize > 100) pageSize = 100;

            using (var db = SqlAccess.Open())
            {
                var parameters = new List<SqlParameter>();
                var where = new List<string>();
                // 口径只认 ST_Person.Is_Del：0 在册、1 注销。
                // 注意：已注销人员通常已经销户，ST_Card 里没有他的行，所以这里必须以 ST_Person 为驱动表，
                // 否则「已注销 / 全部」永远查不到人。在册口径仍只列已开户（有 ST_Card 行）的人，避免出现大量从未开户人员。
                var scope = (personScope ?? "active").Trim().ToLowerInvariant();
                if (scope == "deleted")
                    where.Add("ISNULL(p.Is_Del, 0) = 1");
                else if (scope == "all")
                    where.Add("(ISNULL(p.Is_Del, 0) = 1 OR c.Person_ID IS NOT NULL)");
                else
                    where.Add("ISNULL(p.Is_Del, 0) = 0 AND c.Person_ID IS NOT NULL");

                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    where.Add("(p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR p.Card_No LIKE @kw OR p.id_number LIKE @kw OR delc.Card_No LIKE @kw)");
                    parameters.Add(SqlSession.P("@kw", "%" + keyword.Trim() + "%"));
                }
                if (cardState != null)
                {
                    // 已销户人员没有卡，不能因为 ISNULL(Card_State,0)=0 被当成「正常」
                    where.Add("c.Person_ID IS NOT NULL AND ISNULL(c.Card_State, 0) = @state");
                    parameters.Add(SqlSession.P("@state", cardState.Value));
                }
                if (deptId != null)
                {
                    if (includeChildren)
                    {
                        var deptNo = db.Scalar("SELECT Dept_No FROM dbo.ST_Department WHERE Dept_ID = @id",
                            SqlSession.P("@id", deptId.Value)) as string ?? string.Empty;
                        where.Add("(p.Dept_ID = @deptId OR d.Dept_No LIKE @deptLike)");
                        parameters.Add(SqlSession.P("@deptId", deptId.Value));
                        parameters.Add(SqlSession.P("@deptLike", deptNo + "%"));
                    }
                    else
                    {
                        where.Add("p.Dept_ID = @deptId");
                        parameters.Add(SqlSession.P("@deptId", deptId.Value));
                    }
                }

                var filter = string.Join(" AND ", where);
                // 已销户人员的 ST_Card 行已被删除，用最近一次销户记录补出卡号与销户时间
                const string from = @"
  FROM dbo.ST_Person p
  LEFT JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID
  OUTER APPLY (SELECT TOP 1 dc.Card_No, dc.Del_Date
                 FROM dbo.ST_DeleteCard dc
                WHERE dc.Person_ID = p.Person_ID
                ORDER BY dc.Del_Date DESC) delc
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
  LEFT JOIN dbo.ST_CardType ct ON RTRIM(ct.Type_No) = RTRIM(c.Type_No)";

                var total = db.ScalarInt("SELECT COUNT(1) " + from + " WHERE " + filter, parameters.ToArray());
                parameters.Add(SqlSession.P("@offset", (page - 1) * pageSize));
                parameters.Add(SqlSession.P("@size", pageSize));

                var items = db.Query<CardPersonalRow>(@"
SELECT * FROM (
    SELECT p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
           d.Dept_No AS deptNo, d.Dept_Name AS deptName,
           ISNULL(NULLIF(RTRIM(p.Card_No), ''), delc.Card_No) AS cardNo,
           RTRIM(c.Type_No) AS typeNo, ct.Type_Name AS typeName,
           c.Card_State AS cardState, c.Card_Balance AS balance, c.Card_SmallBalance AS smallBalance,
           p.Is_Del AS personIsDel,
           CASE WHEN c.Person_ID IS NULL AND delc.Del_Date IS NOT NULL THEN 1 ELSE 0 END AS closed,
           delc.Del_Date AS closeDate,
           c.Card_ValidDate AS validDate,
           ROW_NUMBER() OVER (ORDER BY p.Person_No) AS RowNum" + from + @"
     WHERE " + filter + @"
) t WHERE t.RowNum > @offset AND t.RowNum <= @offset + @size ORDER BY t.RowNum", parameters.ToArray());

                foreach (var item in items)
                {
                    item.cardStateText = item.cardState != null
                        ? CardState.Text(item.cardState)
                        : item.closed == true ? "已销户" : null;
                }
                return BsApi.Ok(new { total = total, items = items });
            }
        }

        /// <summary>GET api/card/personal/{personId}：账户全景（余额、限额、状态、有效期）。</summary>
        [HttpGet]
        [Route("{personId:int}")]
        [BsRequire("card:personal:view")]
        public IHttpActionResult Detail(int personId)
        {
            using (var db = SqlAccess.Open())
            {
                var snapshot = CardBiz.Snapshot(db, personId);
                if (snapshot == null)
                {
                    // 已销户人员没有 ST_Card 行（销户时已删除），Snapshot 取不到；
                    // 这里改为按人员 + 最近销户记录返回一个空账户，让「已注销人员」也能查看基本信息与历史流水。
                    var closed = ClosedPerson(db, personId);
                    if (closed == null) return BsApi.Fail(HttpStatusCode.NotFound, "40914", "人员不存在");

                    var closedLogs = db.Query<CardLogRow>(@"
SELECT TOP 10 ID_KEY AS idKey, Op_Type AS opType, Before_State AS beforeState, After_State AS afterState,
       Refund_Amount AS refundAmount, Modify_Fee AS modifyFee, Op_User AS opUser, Op_Time AS opTime, Remark AS remark
  FROM dbo.BS_CardLog WHERE Person_ID = @id ORDER BY Op_Time DESC", SqlSession.P("@id", personId));

                    var isClosed = closed.closeDate != null;
                    return BsApi.Ok(new
                    {
                        person = new
                        {
                            personId = personId,
                            personNo = closed.personNo,
                            personName = closed.personName,
                            deptId = closed.deptId,
                            deptNo = closed.deptNo,
                            deptName = closed.deptName,
                            cardNo = string.IsNullOrWhiteSpace(closed.cardNo) ? closed.lastCardNo : closed.cardNo,
                            cardSn = closed.cardSn,
                            personIsDel = closed.personIsDel,
                        },
                        account = new
                        {
                            typeNo = (string)null,
                            typeName = (string)null,
                            cardState = (int?)null,
                            cardStateText = isClosed ? "已销户" : "未开户",
                            allowedActions = new string[0],
                            closed = isClosed,
                            closeDate = closed.closeDate,
                            newDate = (DateTime?)null,
                            validDate = (DateTime?)null,
                            cardUserNo = (string)null,
                            updateTime = (DateTime?)null,
                            lockReasonText = (string)null,
                            lockTime = (DateTime?)null,
                            pwdConfigured = 0,
                        },
                        amounts = new
                        {
                            balance = 0m,
                            smallBalance = 0m,
                            subsidyFund = 0m,
                            icBalance = 0m,
                            foregift = 0m,
                            charge = 0m,
                            balanceMismatch = false,
                            mismatchNote = (string)null,
                        },
                        limits = new
                        {
                            minBalance = 0m,
                            sfMaxFund = 0m,
                            sfMaxDayFund = 0m,
                            sfLimitTimes = 0,
                            maxIcFunds = 0m,
                            smallDiscount = 100,
                            smallAccountMax = 0m,
                            blackDays = 182,
                        },
                        recentLogs = closedLogs,
                    });
                }

                var recent = db.Query<CardLogRow>(@"
SELECT TOP 10 ID_KEY AS idKey, Op_Type AS opType, Before_State AS beforeState, After_State AS afterState,
       Refund_Amount AS refundAmount, Modify_Fee AS modifyFee, Op_User AS opUser, Op_Time AS opTime, Remark AS remark
  FROM dbo.BS_CardLog WHERE Person_ID = @id ORDER BY Op_Time DESC", SqlSession.P("@id", personId));

                var state = snapshot.cardState ?? 0;
                var balance = snapshot.balance ?? 0m;
                var icBalance = snapshot.icBalance ?? 0m;
                var arrears = BalanceArrearsBiz.ActiveSum(db, personId);
                var mismatch = Math.Abs(balance - icBalance) > 0.009m
                    && !(arrears > 0m && Math.Abs((icBalance + arrears) - balance) <= 0.01m);

                return BsApi.Ok(new
                {
                    person = new
                    {
                        personId = personId,
                        personNo = snapshot.personNo,
                        personName = snapshot.personName,
                        deptId = snapshot.deptId,
                        deptNo = snapshot.deptNo,
                        deptName = snapshot.deptName,
                        cardNo = snapshot.cardNo,
                        cardSn = snapshot.cardSn,
                        personIsDel = snapshot.personIsDel,
                    },
                    account = new
                    {
                        typeNo = snapshot.typeNo,
                        typeName = snapshot.typeName,
                        cardState = state,
                        cardStateText = CardState.Text(state),
                        allowedActions = CardState.AllowedActions(state),
                        closed = false,
                        closeDate = (DateTime?)null,
                        newDate = snapshot.newDate,
                        validDate = snapshot.validDate,
                        cardUserNo = snapshot.cardUserNo,
                        updateTime = snapshot.updateTime,
                        lockReasonText = snapshot.lockReasonText,
                        lockTime = snapshot.lockTime,
                        pwdConfigured = string.IsNullOrWhiteSpace(snapshot.cardPassword) ? 0 : 1,
                    },
                    amounts = new
                    {
                        balance = balance,
                        smallBalance = snapshot.smallBalance ?? 0m,
                        subsidyFund = snapshot.subsidyFund ?? 0m,
                        icBalance = icBalance,
                        foregift = snapshot.foregift ?? 0m,
                        charge = snapshot.charge ?? 0m,
                        balanceMismatch = mismatch,
                        mismatchNote = mismatch ? "库内余额与卡内余额不一致，请核对读卡结果" : null,
                    },
                    limits = new
                    {
                        minBalance = snapshot.minBalance ?? 0m,
                        sfMaxFund = snapshot.sfMaxFund ?? 0m,
                        sfMaxDayFund = snapshot.sfMaxDayFund ?? 0m,
                        sfLimitTimes = snapshot.sfLimitTimes ?? 0,
                        maxIcFunds = snapshot.maxIcFunds ?? 0m,
                        smallDiscount = snapshot.smallDiscount ?? 100,
                        smallAccountMax = snapshot.smallAccountMax ?? 0m,
                        blackDays = snapshot.blackDays ?? 182,
                    },
                    recentLogs = recent,
                });
            }
        }

        /// <summary>
        /// GET api/card/personal/{personId}/flows：统一流水（充值、取款、小账户转入、补贴、消费、换卡、销户退款）。
        /// 时间区间按「日期」口径取半开区间 [起始日 00:00:00, 截止日次日 00:00:00)，截止日当天发生的流水也能查到。
        /// 单次查询时间跨度不超过 1 年；按类型分查后合并，避免对全部流水表做全表扫描。
        /// </summary>
        [HttpGet]
        [Route("{personId:int}/flows")]
        [BsRequire("card:personal:view")]
        public IHttpActionResult Flows(
            int personId,
            string startTime = null,
            string endTime = null,
            string types = null,
            int page = 1,
            int pageSize = 20)
        {
            page = CardRules.ClampPage(page);
            pageSize = CardRules.ClampPageSize(pageSize, 20);
            if (pageSize > 100) pageSize = 100;

            var endParsed = CardRules.ParseDate(endTime);
            var endDay = endParsed == null ? DateTime.Today : endParsed.Value.Date;
            var endExclusive = endDay.AddDays(1);
            var startParsed = CardRules.ParseDate(startTime);
            var start = startParsed == null ? endExclusive.AddYears(-1) : startParsed.Value.Date;
            if (start > endDay) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "开始时间不能晚于结束时间");
            if (start < endExclusive.AddYears(-1)) return BsApi.Fail(HttpStatusCode.BadRequest, "40009", "单次查询时间跨度不能超过 1 年");

            var selected = ParseFlowTypes(types);
            var end = endExclusive.AddSeconds(-1);
            using (var db = SqlAccess.Open())
            {
                var body = BuildFlowUnionSql(selected);
                var parameters = new List<SqlParameter>();
                parameters.Add(SqlSession.P("@id", personId));
                parameters.Add(SqlSession.P("@start", start));
                parameters.Add(SqlSession.P("@end", endExclusive));

                if (body.Length == 0)
                    return BsApi.Ok(new
                    {
                        total = 0,
                        items = new CardFlowRow[0],
                        start = start,
                        end = end,
                        types = selected.ToArray(),
                        rangeDays = (endExclusive - start).TotalDays,
                    });

                var total = db.ScalarInt("SELECT COUNT(1) FROM (" + body + ") f", parameters.ToArray());
                parameters.Add(SqlSession.P("@offset", (page - 1) * pageSize));
                parameters.Add(SqlSession.P("@size", pageSize));

                var items = db.Query<CardFlowRow>(@"
SELECT * FROM (
    SELECT f.*, ROW_NUMBER() OVER (ORDER BY f.flowTime DESC) AS RowNum FROM (" + body + @") f
) t WHERE t.RowNum > @offset AND t.RowNum <= @offset + @size ORDER BY t.RowNum", parameters.ToArray());

                foreach (var item in items) item.flowTypeName = FlowTypeText(item.flowType);
                return BsApi.Ok(new
                {
                    total = total,
                    items = items,
                    start = start,
                    end = end,
                    types = selected.ToArray(),
                    rangeDays = (endExclusive - start).TotalDays,
                });
            }
        }

        /// <summary>
        /// GET api/card/personal/{personId}/flows/export：按当前筛选条件（时间区间 + 流水类型）导出统一流水 xlsx，上限 5000 条。
        /// 时间口径与列表一致：[起始日 00:00:00, 截止日次日 00:00:00)。
        /// </summary>
        [HttpGet]
        [Route("{personId:int}/flows/export")]
        [BsRequire("card:personal:export")]
        public IHttpActionResult ExportFlows(
            int personId,
            string startTime = null,
            string endTime = null,
            string types = null)
        {
            var endParsed = CardRules.ParseDate(endTime);
            var endDay = endParsed == null ? DateTime.Today : endParsed.Value.Date;
            var endExclusive = endDay.AddDays(1);
            var startParsed = CardRules.ParseDate(startTime);
            var start = startParsed == null ? endExclusive.AddYears(-1) : startParsed.Value.Date;
            if (start > endDay) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "开始时间不能晚于结束时间");
            if (start < endExclusive.AddYears(-1)) return BsApi.Fail(HttpStatusCode.BadRequest, "40009", "单次查询时间跨度不能超过 1 年");

            var selected = ParseFlowTypes(types);
            var userNo = BsIdentity.CurrentUserNo() ?? string.Empty;
            using (var db = SqlAccess.Open())
            {
                // 已销户人员没有 ST_Card 行，但历史流水仍可导出，表头用人员信息兜底
                var snapshot = CardBiz.Snapshot(db, personId);
                var closedPerson = snapshot == null ? ClosedPerson(db, personId) : null;
                if (snapshot == null && closedPerson == null) return BsApi.Fail(HttpStatusCode.NotFound, "40914", "人员不存在");
                var personNoText = snapshot != null ? snapshot.personNo : closedPerson.personNo;
                var personNameText = snapshot != null ? snapshot.personName : closedPerson.personName;
                var deptNameText = snapshot != null ? snapshot.deptName : closedPerson.deptName;
                var cardNoText = snapshot != null
                    ? snapshot.cardNo
                    : (string.IsNullOrWhiteSpace(closedPerson.cardNo) ? closedPerson.lastCardNo : closedPerson.cardNo);

                var body = BuildFlowUnionSql(selected);
                var flows = body.Length == 0
                    ? new List<CardFlowRow>()
                    : db.Query<CardFlowRow>("SELECT * FROM (" + body + ") t ORDER BY t.flowTime DESC",
                        SqlSession.P("@id", personId), SqlSession.P("@start", start), SqlSession.P("@end", endExclusive));

                var typeText = string.Join("、", selected.Select(FlowTypeText));
                var rows = new List<string[]>();
                rows.Add(new[] { "统一流水", string.Empty, string.Empty, string.Empty });
                rows.Add(new[] { "人员编号", personNoText ?? string.Empty, "姓名", personNameText ?? string.Empty });
                rows.Add(new[] { "部门", deptNameText ?? string.Empty, "卡号", cardNoText ?? string.Empty });
                rows.Add(new[]
                {
                    "查询区间",
                    start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 至 " + endDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    "流水类型",
                    typeText,
                });
                rows.Add(new[]
                {
                    "导出时间",
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    "操作员",
                    userNo,
                });
                rows.Add(new[]
                {
                    "记录数",
                    Math.Min(flows.Count, 5000).ToString(CultureInfo.InvariantCulture),
                    "上限",
                    "5000",
                });
                rows.Add(new string[0]);
                rows.Add(new[] { "时间", "类型", "金额", "方向", "余额快照", "操作员", "备注", "来源表" });

                foreach (var flow in flows.Take(5000))
                {
                    rows.Add(new[]
                    {
                        flow.flowTime == null ? string.Empty : flow.flowTime.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                        FlowTypeText(flow.flowType),
                        (flow.amount ?? 0m).ToString("0.00", CultureInfo.InvariantCulture),
                        DirectionText(flow.direction),
                        flow.balance == null ? string.Empty : flow.balance.Value.ToString("0.00", CultureInfo.InvariantCulture),
                        flow.opUser ?? string.Empty,
                        flow.remark ?? string.Empty,
                        flow.sourceTable ?? string.Empty,
                    });
                }

                var bytes = CardXlsx.Build("统一流水", rows, new[] { 2 });
                var personKey = personNoText ?? personId.ToString(CultureInfo.InvariantCulture);
                var fileName = "统一流水_" + personKey + "_" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".xlsx";

                BsAudit.Log("card-personal", "export-flows", "card", personId.ToString(CultureInfo.InvariantCulture),
                    null, new { flowCount = Math.Min(flows.Count, 5000), start = start, end = endExclusive, fileName = fileName });

                return ResponseMessage(FileContent(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName));
            }
        }

        /// <summary>POST api/card/personal/{personId}/change-password：改密（先写卡、后写库）。</summary>
        [HttpPost]
        [Route("{personId:int}/change-password")]
        [BsRequire("card:personal:changePwd")]
        public IHttpActionResult ChangePassword(int personId, [FromBody] CardChangePwdRequest request)
        {
            if (request == null) request = new CardChangePwdRequest();
            var userNo = BsIdentity.CurrentUserNo() ?? string.Empty;
            using (var db = SqlAccess.Open())
            {
                var snapshot = CardBiz.Snapshot(db, personId);
                if (snapshot == null) return BsApi.Fail(HttpStatusCode.NotFound, "40914", "该人员尚未开户或已销户，不能修改帐户密码");

                var state = snapshot.cardState ?? 0;
                if (state == CardState.Frozen)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40910", "冻结状态不允许修改帐户密码，请先解冻");

                string pwdError;
                if (!CardCrypto.IsValidPassword(request.NewPassword, false, out pwdError))
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40012", pwdError);
                if (CardCrypto.PasswordEquals(snapshot.cardPassword, request.NewPassword))
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40012", "新密码不能与当前密码相同");

                // 旧密码或复核码
                var locked = CardBiz.PasswordLockedUntil(db, personId);
                if (locked != null)
                    return BsApi.Fail(HttpStatusCode.Forbidden, "40301",
                        "帐户密码连续错误已锁定，请于 " + locked.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " 后重试");

                var authError = string.Empty;
                var authOk = !string.IsNullOrWhiteSpace(request.AuthCode) && CardCrypto.VerifySuperPassword(db, request.AuthCode, out authError);
                if (!authOk)
                {
                    if (string.IsNullOrWhiteSpace(snapshot.cardPassword))
                        return BsApi.Fail(HttpStatusCode.Forbidden, "40301", "该卡未设置密码，请使用复核码验证身份");
                    if (!CardCrypto.PasswordEquals(snapshot.cardPassword, request.OldPassword))
                    {
                        var maxFail = CardBiz.ConfigInt(db, "Card.Pwd.MaxFail", 5);
                        int fails;
                        DateTime? until;
                        CardBiz.PasswordFailed(db, personId, maxFail, CardBiz.ConfigInt(db, "Card.Pwd.LockMinutes", 10), out fails, out until);
                        return BsApi.Fail(HttpStatusCode.Forbidden, "40301", until == null
                            ? "原密码不正确，还可尝试 " + Math.Max(0, maxFail - fails) + " 次"
                            : "原密码连续错误，已锁定至 " + until.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                    }
                }

                // 写卡与写库不在同一事务内：参数为 1 时必须先由读卡器写入成功
                var syncCard = CardBiz.ConfigInt(db, "Card.Pwd.SyncCard", 1) == 1;
                if (syncCard && !request.CardWritten)
                    return BsApi.Fail((HttpStatusCode)422, "42201", "请先通过读卡器写入新密码，写卡成功后再提交；BS 不直接操作硬件");

                var newPwd = CardCrypto.EncryptPassword(request.NewPassword);
                db.Begin();
                try
                {
                    var affected = db.Exec("UPDATE dbo.ST_Card SET Card_Password = @pwd, Update_Time = GETDATE() WHERE Person_ID = @id",
                        SqlSession.P("@pwd", newPwd), SqlSession.P("@id", personId));
                    if (affected == 0)
                    {
                        db.Rollback();
                        return BsApi.Fail(HttpStatusCode.NotFound, "40914", "账户不存在，请刷新后重试");
                    }

                    CardBiz.PasswordPassed(db, personId);
                    CardBiz.TouchExt(db, personId, snapshot.cardNo, "CHANGEPWD", userNo, null, null, null);

                    var remark = string.IsNullOrWhiteSpace(request.Remark) ? "修改帐户密码" : request.Remark.Trim();
                    var entry = new CardLogEntry();
                    entry.PersonId = personId;
                    entry.CardNo = snapshot.cardNo;
                    entry.OpType = "CHANGEPWD";
                    entry.BeforeState = state;
                    entry.AfterState = state;
                    entry.Source = "WEB";
                    entry.OpUser = userNo;
                    entry.ClientIp = ClientIp();
                    entry.Remark = CardBiz.Cut(remark, 200);
                    entry.Ext1 = request.CardWritten ? "卡内已同步" : "仅写库";
                    CardBiz.WriteLog(db, entry);
                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    BsAudit.Log("card-personal", "change-password", "card", personId.ToString(CultureInfo.InvariantCulture), null, null, false, ex.Message);
                    return BsApi.ServerError("写库失败，卡内可能已改为新密码，请重试：" + ex.Message);
                }

                BsAudit.Log("card-personal", "change-password", "card", personId.ToString(CultureInfo.InvariantCulture),
                    new { passwordChanged = true }, new { cardWritten = request.CardWritten });
                return BsApi.Ok(new
                {
                    personId = personId,
                    cardWritten = request.CardWritten,
                    synced = request.CardWritten && syncCard,
                }, request.CardWritten ? "帐户密码已修改，卡内与库内已同步" : "帐户密码已修改，但卡内未同步，终端可能仍使用旧密码");
            }
        }

        /// <summary>GET api/card/personal/{personId}/export：导出账户摘要与近一年流水（xlsx）。</summary>
        [HttpGet]
        [Route("{personId:int}/export")]
        [BsRequire("card:personal:export")]
        public IHttpActionResult Export(int personId)
        {
            using (var db = SqlAccess.Open())
            {
                var snapshot = CardBiz.Snapshot(db, personId);
                var closedPerson = snapshot == null ? ClosedPerson(db, personId) : null;
                if (snapshot == null && closedPerson == null) return BsApi.Fail(HttpStatusCode.NotFound, "40914", "人员不存在");
                var isClosed = snapshot == null;
                var personNoText = snapshot != null ? snapshot.personNo : closedPerson.personNo;
                var personNameText = snapshot != null ? snapshot.personName : closedPerson.personName;
                var deptNameText = snapshot != null ? snapshot.deptName : closedPerson.deptName;
                var cardNoText = snapshot != null
                    ? snapshot.cardNo
                    : (string.IsNullOrWhiteSpace(closedPerson.cardNo) ? closedPerson.lastCardNo : closedPerson.cardNo);
                var stateText = isClosed ? "已销户" : CardState.Text(snapshot.cardState);

                var userNo = BsIdentity.CurrentUserNo() ?? string.Empty;
                var endExclusive = DateTime.Today.AddDays(1);
                var start = endExclusive.AddYears(-1);
                var flows = db.Query<CardFlowRow>("SELECT * FROM (" + BuildFlowUnionSql(ParseFlowTypes(null)) + ") t ORDER BY t.flowTime DESC",
                    SqlSession.P("@id", personId), SqlSession.P("@start", start), SqlSession.P("@end", endExclusive));

                var rows = new List<string[]>();
                rows.Add(new[] { "个人账户明细", string.Empty, string.Empty });
                rows.Add(new[] { "人员编号", personNoText ?? string.Empty, "姓名", personNameText ?? string.Empty });
                rows.Add(new[] { "部门", deptNameText ?? string.Empty, "卡号", cardNoText ?? string.Empty });
                rows.Add(new[] { "帐户类别", isClosed ? string.Empty : (snapshot.typeNo ?? string.Empty) + " " + (snapshot.typeName ?? string.Empty), "卡状态", stateText });
                rows.Add(new[] { "主账户余额", (isClosed ? 0m : (snapshot.balance ?? 0m)).ToString("0.00", CultureInfo.InvariantCulture), "小账户余额", (isClosed ? 0m : (snapshot.smallBalance ?? 0m)).ToString("0.00", CultureInfo.InvariantCulture) });
                rows.Add(new[] { "押金", (isClosed ? 0m : (snapshot.foregift ?? 0m)).ToString("0.00", CultureInfo.InvariantCulture), "卡费", (isClosed ? 0m : (snapshot.charge ?? 0m)).ToString("0.00", CultureInfo.InvariantCulture) });
                rows.Add(new[]
                {
                    "有效期",
                    snapshot == null
                        ? (isClosed ? "已销户" : string.Empty)
                        : (snapshot.validDate == null ? string.Empty : snapshot.validDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    "导出时间",
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                });
                rows.Add(new[]
                {
                    "操作员",
                    userNo,
                    "流水区间",
                    start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 至 " + endExclusive.AddSeconds(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                });
                rows.Add(new string[0]);
                rows.Add(new[] { "时间", "类型", "金额", "方向", "余额快照", "操作员", "备注", "来源表" });

                foreach (var flow in flows.Take(5000))
                {
                    rows.Add(new[]
                    {
                        flow.flowTime == null ? string.Empty : flow.flowTime.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                        FlowTypeText(flow.flowType),
                        (flow.amount ?? 0m).ToString("0.00", CultureInfo.InvariantCulture),
                        DirectionText(flow.direction),
                        (flow.balance ?? 0m).ToString("0.00", CultureInfo.InvariantCulture),
                        flow.opUser ?? string.Empty,
                        flow.remark ?? string.Empty,
                        flow.sourceTable ?? string.Empty,
                    });
                }

                var bytes = CardXlsx.Build("个人账户", rows, new[] { 2 });
                var personKey = personNoText ?? personId.ToString(CultureInfo.InvariantCulture);
                var fileName = "个人账户_" + personKey + "_" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".xlsx";

                BsAudit.Log("card-personal", "export", "card", personId.ToString(CultureInfo.InvariantCulture),
                    null, new { flowCount = flows.Count, fileName = fileName });

                return ResponseMessage(FileContent(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName));
            }
        }

        /* ---------------- 内部方法 ---------------- */

        private static string ClientIp()
        {
            var context = HttpContext.Current;
            if (context == null || context.Request == null) return string.Empty;
            return context.Request.UserHostAddress ?? string.Empty;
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

        /// <summary>
        /// 拼装统一流水 UNION 主体（不含首个 UNION ALL）。参数固定为 @id / @start / @end，
        /// 时间条件统一用半开区间 [@start, @end)，@end 传「截止日次日 00:00:00」，截止日当天记录不会被漏掉。
        /// </summary>
        private static string BuildFlowUnionSql(HashSet<string> selected)
        {
            var union = new StringBuilder();
            if (selected.Contains("SUPPLY"))
                union.Append(@"
UNION ALL SELECT f.Supply_Date AS flowTime, 'SUPPLY' AS flowType, f.Supply_Fund AS amount, 'IN' AS direction,
       f.Card_Balance AS balance, '操作前余额' AS balanceLabel, f.User_No AS opUser, f.Remark AS remark, 'ST_SupplyFund' AS sourceTable
  FROM dbo.ST_SupplyFund f WHERE f.Person_ID = @id AND f.Supply_Date >= @start AND f.Supply_Date < @end");
            if (selected.Contains("TAKE"))
                union.Append(@"
UNION ALL SELECT f.Take_Date, 'TAKE', f.Take_Fund, 'OUT', f.Card_Balance, '操作前余额', f.User_No, f.Remark, 'ST_TakeFund'
  FROM dbo.ST_TakeFund f WHERE f.Person_ID = @id AND f.Take_Date >= @start AND f.Take_Date < @end");
            if (selected.Contains("TRANSFER"))
                union.Append(@"
UNION ALL SELECT f.Transfer_Date, 'TRANSFER', f.Transfer_Fund, 'INNER', f.Card_Balance, '操作前余额', f.User_No, f.Remark, 'ST_TransferAccount'
  FROM dbo.ST_TransferAccount f WHERE f.Person_ID = @id AND f.Transfer_Date >= @start AND f.Transfer_Date < @end");
            if (selected.Contains("SUBSIDY"))
                union.Append(@"
UNION ALL SELECT f.Subsidy_Date, 'SUBSIDY', f.Subsidy_Fund, 'IN', NULL, NULL, f.User_No, f.Remark, 'ST_Subsidy'
  FROM dbo.ST_Subsidy f WHERE f.Person_ID = @id AND f.Subsidy_Date >= @start AND f.Subsidy_Date < @end");
            if (selected.Contains("CONSUME"))
                union.Append(@"
UNION ALL SELECT f.Consume_Time, 'CONSUME', f.Consume_Fund, 'OUT', f.Card_Balance, '操作后余额', NULL, f.Remark, 'XF_Consume'
  FROM dbo.XF_Consume f WHERE f.Person_ID = @id AND f.Consume_Time >= @start AND f.Consume_Time < @end");
            if (selected.Contains("ALTER"))
                union.Append(@"
UNION ALL SELECT f.Alter_Date, 'ALTER', f.Alter_Fee, 'OUT', NULL, NULL, f.User_No, f.Remark, 'ST_AlterCard'
  FROM dbo.ST_AlterCard f WHERE f.Person_ID = @id AND f.Alter_Date >= @start AND f.Alter_Date < @end");
            if (selected.Contains("DELETE"))
                union.Append(@"
UNION ALL SELECT f.Del_Date, 'DELETE', f.Fact_Fund, 'OUT', NULL, NULL, f.User_No, f.Remark, 'ST_DeleteCard'
  FROM dbo.ST_DeleteCard f WHERE f.Person_ID = @id AND f.Del_Date >= @start AND f.Del_Date < @end");
            if (union.Length == 0) return string.Empty;
            return union.ToString().TrimStart().Substring("UNION ALL".Length);
        }

        private static HashSet<string> ParseFlowTypes(string types)
        {
            if (string.IsNullOrWhiteSpace(types)) return new HashSet<string>(AllFlowTypes, StringComparer.OrdinalIgnoreCase);
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var parts = types.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                var value = part.Trim().ToUpperInvariant();
                if (AllFlowTypes.Contains(value)) set.Add(value);
            }
            return set.Count == 0 ? new HashSet<string>(AllFlowTypes, StringComparer.OrdinalIgnoreCase) : set;
        }

        private static string FlowTypeText(string type)
        {
            var value = (type ?? string.Empty).ToUpperInvariant();
            if (value == "SUPPLY") return "充值";
            if (value == "TAKE") return "取款";
            if (value == "TRANSFER") return "小账户转入";
            if (value == "SUBSIDY") return "补贴发放";
            if (value == "CONSUME") return "消费";
            if (value == "ALTER") return "换卡";
            if (value == "DELETE") return "销户退款";
            return type ?? string.Empty;
        }

        /// <summary>
        /// 已销户人员（ST_Card 无行）的人员信息：用最近一次 ST_DeleteCard 记录补出卡号与销户时间。
        /// 人员不存在时返回 null。
        /// </summary>
        private static CardClosedPersonRow ClosedPerson(SqlSession db, int personId)
        {
            return db.QuerySingle<CardClosedPersonRow>(@"
SELECT p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
       d.Dept_ID AS deptId, d.Dept_No AS deptNo, d.Dept_Name AS deptName,
       RTRIM(p.Card_No) AS cardNo, p.Card_SN AS cardSn, p.Is_Del AS personIsDel,
       delc.Card_No AS lastCardNo, delc.Del_Date AS closeDate
  FROM dbo.ST_Person p
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
  OUTER APPLY (SELECT TOP 1 dc.Card_No, dc.Del_Date
                 FROM dbo.ST_DeleteCard dc
                WHERE dc.Person_ID = p.Person_ID
                ORDER BY dc.Del_Date DESC) delc
 WHERE p.Person_ID = @id", SqlSession.P("@id", personId));
        }

        private static string DirectionText(string direction)
        {
            var value = (direction ?? string.Empty).ToUpperInvariant();
            if (value == "IN") return "入";
            if (value == "OUT") return "出";
            if (value == "INNER") return "内部";
            return direction ?? string.Empty;
        }
    }

    public class CardPersonalRow
    {
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public string deptNo { get; set; }
        public string deptName { get; set; }
        public string cardNo { get; set; }
        public string typeNo { get; set; }
        public string typeName { get; set; }
        public int? cardState { get; set; }
        public string cardStateText { get; set; }
        public decimal? balance { get; set; }
        public decimal? smallBalance { get; set; }
        /// <summary>人员是否已注销：只取 ST_Person.Is_Del，0 在册、1 注销</summary>
        public bool? personIsDel { get; set; }
        /// <summary>是否已销户：ST_Card 无行且 ST_DeleteCard 有记录</summary>
        public bool? closed { get; set; }
        /// <summary>最近一次销户时间</summary>
        public DateTime? closeDate { get; set; }
        public DateTime? validDate { get; set; }
    }

    /// <summary>已销户人员（ST_Card 无行）的人员信息，卡号与销户时间取自最近一次销户记录。</summary>
    public class CardClosedPersonRow
    {
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public int? deptId { get; set; }
        public string deptNo { get; set; }
        public string deptName { get; set; }
        public string cardNo { get; set; }
        public string cardSn { get; set; }
        public bool? personIsDel { get; set; }
        public string lastCardNo { get; set; }
        public DateTime? closeDate { get; set; }
    }

    public class CardFlowRow
    {
        public DateTime? flowTime { get; set; }
        public string flowType { get; set; }
        public string flowTypeName { get; set; }
        public decimal? amount { get; set; }
        public string direction { get; set; }
        public decimal? balance { get; set; }
        public string balanceLabel { get; set; }
        public string opUser { get; set; }
        public string remark { get; set; }
        public string sourceTable { get; set; }
    }

    public class CardChangePwdRequest
    {
        public string OldPassword { get; set; }
        public string AuthCode { get; set; }
        public string NewPassword { get; set; }
        public bool CardWritten { get; set; }
        public string Remark { get; set; }
    }
}
