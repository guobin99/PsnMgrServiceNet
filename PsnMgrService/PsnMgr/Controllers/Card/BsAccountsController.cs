using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Card
{
    /// <summary>
    /// 开户与销户。账户权威数据在 ST_Card（一人一条，主键 Person_ID），卡号在 ST_Person.Card_No。
    /// 所有资金动作与流水在同一事务内完成：卡表、流水表、人员卡号、审计要么全部成功，要么全部回滚。
    /// </summary>
    [RoutePrefix("api/card/accounts")]
    public class BsAccountsController : ApiController
    {
        private const string AccountSelect = @"
SELECT c.Person_ID             AS personId,
       p.Person_No             AS personNo,
       p.Person_Name           AS personName,
       p.Dept_ID               AS deptId,
       d.Dept_No               AS deptNo,
       d.Dept_Name             AS deptName,
       p.Card_No               AS cardNo,
       p.Card_SN               AS cardSn,
       p.Is_Del                AS personIsDel,
       RTRIM(c.Type_No)        AS typeNo,
       ct.Type_Name            AS typeName,
       c.Card_State            AS cardState,
       c.Card_Balance          AS balance,
       c.Card_SmallBalance     AS smallBalance,
       c.Subsidy_Fund          AS subsidyFund,
       c.IC_Balance            AS icBalance,
       c.Card_Foregift         AS foregift,
       c.Card_Charge           AS charge,
       c.Card_NewDate          AS newDate,
       c.Card_ValidDate        AS validDate,
       c.Card_Password         AS cardPassword,
       CASE WHEN LEN(ISNULL(c.Card_Password, '')) > 0 THEN 1 ELSE 0 END AS pwdConfigured,
       c.User_No               AS cardUserNo,
       c.Update_Time           AS updateTime,
       ct.Validity             AS validity,
       ct.Min_Balance          AS minBalance,
       ct.SF_Max_Fund          AS sfMaxFund,
       ct.SF_Max_DayFund       AS sfMaxDayFund,
       ct.SF_LimitTimes        AS sfLimitTimes,
       ct.Max_IcFunds          AS maxIcFunds,
       ct.Small_Discount       AS smallDiscount,
       ISNULL(ci.SmallAccount_Max, 0) AS smallAccountMax,
       ISNULL(ci.Day_DelSysBlack, 182) AS blackDays
  FROM dbo.ST_Card c
  INNER JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID
  LEFT  JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
  LEFT  JOIN dbo.ST_CardType ct ON RTRIM(ct.Type_No) = RTRIM(c.Type_No)
  OUTER APPLY (SELECT TOP 1 * FROM dbo.ST_CardInfo ORDER BY Card_Type) ci";

        /// <summary>GET api/card/accounts：账户分页查询；opened=false 时只查未开户人员。</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("card:accountOpen:view")]
        public IHttpActionResult List(string keyword = null, string typeNo = null, int? cardState = null,
            int? deptId = null, bool includeChildren = true, bool? opened = null, bool includeDeleted = false,
            int page = 1, int pageSize = 20)
        {
            page = CardRules.ClampPage(page);
            pageSize = CardRules.ClampPageSize(pageSize, 20);
            if (pageSize > 100) pageSize = 100;

            using (var db = SqlAccess.Open())
            {
                var parameters = new List<SqlParameter>();
                var where = new List<string>();
                where.Add(includeDeleted ? "1 = 1" : "ISNULL(p.Is_Del, 0) = 0");

                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    where.Add("(p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR p.Card_No LIKE @kw OR p.id_number LIKE @kw)");
                    parameters.Add(SqlSession.P("@kw", "%" + keyword.Trim() + "%"));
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

                if (opened == false)
                {
                    var personFilter = string.Join(" AND ", where);
                    var totalUnopened = db.ScalarInt(
                        "SELECT COUNT(1) FROM dbo.ST_Person p LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID " +
                        "LEFT JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID WHERE c.Person_ID IS NULL AND " + personFilter,
                        parameters.ToArray());

                    parameters.Add(SqlSession.P("@offset", (page - 1) * pageSize));
                    parameters.Add(SqlSession.P("@size", pageSize));
                    var unopened = db.Query<CardAccountRow>(@"
SELECT * FROM (
    SELECT q.personId, q.personNo, q.personName, q.deptId, q.deptNo, q.deptName, q.cardNo, q.cardSn, q.personIsDel,
           ROW_NUMBER() OVER (ORDER BY q.deptNo, q.personNo) AS RowNum
      FROM (
        SELECT p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
               p.Dept_ID AS deptId, d.Dept_No AS deptNo, d.Dept_Name AS deptName,
               p.Card_No AS cardNo, p.Card_SN AS cardSn, p.Is_Del AS personIsDel
          FROM dbo.ST_Person p
          LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
          LEFT JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID
         WHERE c.Person_ID IS NULL AND " + personFilter + @"
      ) q
) t WHERE t.RowNum > @offset AND t.RowNum <= @offset + @size ORDER BY t.RowNum", parameters.ToArray());

                    return BsApi.Ok(new { total = totalUnopened, items = unopened });
                }

                if (!string.IsNullOrWhiteSpace(typeNo))
                {
                    where.Add("RTRIM(c.Type_No) = @typeNo");
                    parameters.Add(SqlSession.P("@typeNo", typeNo.Trim()));
                }
                if (cardState != null)
                {
                    where.Add("ISNULL(c.Card_State, 0) = @state");
                    parameters.Add(SqlSession.P("@state", cardState.Value));
                }

                var filter = string.Join(" AND ", where);
                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Card c INNER JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID " +
                                         "LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID WHERE " + filter, parameters.ToArray());
                parameters.Add(SqlSession.P("@offset", (page - 1) * pageSize));
                parameters.Add(SqlSession.P("@size", pageSize));

                var items = db.Query<CardAccountRow>(@"
SELECT * FROM (
    SELECT q.*, ROW_NUMBER() OVER (ORDER BY q.deptNo, q.personNo) AS RowNum
      FROM (" + AccountSelect + " WHERE " + filter + @") q
) t WHERE t.RowNum > @offset AND t.RowNum <= @offset + @size ORDER BY t.RowNum", parameters.ToArray());

                foreach (var item in items)
                {
                    item.cardStateText = CardState.Text(item.cardState);
                    // 帐户密码：Card_Password 存的是 CS 后台 EncryptStr 的密文，这里按同一算法还原成明文供柜面核对
                    item.cardPassword = string.IsNullOrWhiteSpace(item.cardPassword)
                        ? null
                        : CardCrypto.DecryptPassword(item.cardPassword);
                    item.pwdConfigured = string.IsNullOrWhiteSpace(item.cardPassword) ? 0 : 1;
                }
                return BsApi.Ok(new { total, items });
            }
        }

        /// <summary>GET api/card/accounts/export：按筛选条件导出已开户账户 xlsx。</summary>
        [HttpGet]
        [Route("export")]
        [BsRequire("card:accountOpen:view")]
        public IHttpActionResult Export(string keyword = null, string typeNo = null, int? cardState = null,
            int? deptId = null, bool includeChildren = true, bool includeDeleted = false)
        {
            const int limit = 20000;
            using (var db = SqlAccess.Open())
            {
                var parameters = new List<SqlParameter>();
                var where = new List<string>();
                where.Add(includeDeleted ? "1 = 1" : "ISNULL(p.Is_Del, 0) = 0");

                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    where.Add("(p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR p.Card_No LIKE @kw OR p.id_number LIKE @kw)");
                    parameters.Add(SqlSession.P("@kw", "%" + keyword.Trim() + "%"));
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
                if (!string.IsNullOrWhiteSpace(typeNo))
                {
                    where.Add("RTRIM(c.Type_No) = @typeNo");
                    parameters.Add(SqlSession.P("@typeNo", typeNo.Trim()));
                }
                if (cardState != null)
                {
                    where.Add("ISNULL(c.Card_State, 0) = @state");
                    parameters.Add(SqlSession.P("@state", cardState.Value));
                }

                var filter = string.Join(" AND ", where);
                var rows = db.Query<CardAccountRow>(AccountSelect + " WHERE " + filter + " ORDER BY d.Dept_No, p.Person_No",
                    parameters.ToArray());
                if (rows.Count > limit) return BsApi.BadRequest("导出上限 " + limit + " 行，请缩小查询范围");

                var table = new List<string[]>();
                table.Add(new[]
                {
                    "人员编号", "姓名", "部门", "卡号", "帐户类别", "状态", "主账户", "小账户", "押金",
                    "开户时间", "有效期", "帐户密码", "操作员", "更新时间",
                });
                foreach (var row in rows)
                {
                    var typeText = row.typeNo == null ? string.Empty : (row.typeNo + " " + (row.typeName ?? string.Empty)).Trim();
                    var pwd = string.IsNullOrWhiteSpace(row.cardPassword) ? string.Empty : CardCrypto.DecryptPassword(row.cardPassword);
                    table.Add(new[]
                    {
                        row.personNo ?? string.Empty,
                        row.personName ?? string.Empty,
                        row.deptName ?? string.Empty,
                        row.cardNo ?? string.Empty,
                        typeText,
                        CardState.Text(row.cardState),
                        (row.balance ?? 0m).ToString("0.00", CultureInfo.InvariantCulture),
                        (row.smallBalance ?? 0m).ToString("0.00", CultureInfo.InvariantCulture),
                        (row.foregift ?? 0m).ToString("0.00", CultureInfo.InvariantCulture),
                        row.newDate == null ? string.Empty : row.newDate.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                        row.validDate == null ? "长期" : row.validDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        pwd,
                        row.cardUserNo ?? string.Empty,
                        row.updateTime == null ? string.Empty : row.updateTime.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    });
                }

                var bytes = CardXlsx.Build("已开户账户", table, null);
                BsAudit.Log("card-account", "export", "card", null, null,
                    new { total = rows.Count, keyword, deptId, typeNo, cardState });
                return ResponseMessage(FileContent(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    "accounts_" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".xlsx"));
            }
        }

        /// <summary>GET api/card/accounts/open-options：开户初始数据（帐户类别、账户信息、参数）。</summary>
        [HttpGet]
        [Route("open-options")]
        [BsRequire("card:accountOpen:view")]
        public IHttpActionResult OpenOptions()
        {
            using (var db = SqlAccess.Open())
            {
                var types = db.Query<CardTypeRow>(@"
SELECT RTRIM(t.Type_No) AS typeNo, t.Type_Name AS typeName, ISNULL(t.Validity, 0) AS validity,
       ISNULL(t.Min_Balance, 0) AS minBalance, ISNULL(t.Subsidy, 0) AS subsidy, ISNULL(t.Max_IcFunds, 0) AS maxIcFunds,
       ISNULL(t.SF_Max_Fund, 0) AS sfMaxFund, ISNULL(t.SF_Max_DayFund, 0) AS sfMaxDayFund,
       ISNULL(t.SF_LimitTimes, 0) AS sfLimitTimes, ISNULL(t.SF_Max_Count, 0) AS sfMaxCount,
       ISNULL(t.SF_Discount, 100) AS sfDiscount, ISNULL(t.LH_Max_Fund, 0) AS lhMaxFund,
       ISNULL(t.LH_Max_DayFund, 0) AS lhMaxDayFund, ISNULL(t.LH_Discount, 100) AS lhDiscount,
       ISNULL(t.Small_Discount, 100) AS smallDiscount, ISNULL(t.Is_OnlySubsidy, 0) AS isOnlySubsidy,
       ISNULL(t.Is_Del, 0) AS isDel,
       ISNULL(ci.Card_Foregift, 0) AS foregift, ISNULL(ci.Card_Charge, 0) AS charge,
       ISNULL(ci.SmallAccount_Max, 0) AS smallAccountMax
  FROM dbo.ST_CardType t
  OUTER APPLY (SELECT TOP 1 * FROM dbo.ST_CardInfo ORDER BY Card_Type) ci
 WHERE ISNULL(t.Is_Del, 0) = 0
 ORDER BY t.Type_No");

                // 卡类型取「账户信息设置」的唯一记录；只有 IC 卡才有小账户（电子钱包）概念
                var cardType = CardBiz.CardInfoCardType(db);
                return BsApi.Ok(new
                {
                    items = types,
                    isPersonNoAsCardNo = CardBiz.ConfigInt(db, "IsPersonNoAsCardNo", 0),
                    idCardLen = CardBiz.ConfigInt(db, "IDCardLen", 10),
                    supplyRemark = CardBiz.Config(db, "Card.Open.SupplyRemark", "开户充值"),
                    pwdVerifyMode = CardBiz.Config(db, "Card.PwdVerify.Mode", "Card"),
                    blacklistCheck = CardBiz.ConfigInt(db, "Card.Open.CheckBlacklist", 1),
                    cardType,
                    isIcCard = CardBiz.IsIcCardType(cardType),
                });
            }
        }

        /// <summary>GET api/card/accounts/available：卡号可用性即时校验。</summary>
        [HttpGet]
        [Route("available")]
        [BsRequire("card:accountOpen:view")]
        public IHttpActionResult Available(string cardNo = null, int personId = 0)
        {
            var no = (cardNo ?? string.Empty).Trim();
            if (no.Length == 0) return BsApi.Ok(new { cardNo = no, available = false, reason = "请输入卡号" });
            if (!CardRules.IsValidCardNo(no) || no.Length > 12)
                return BsApi.Ok(new { cardNo = no, available = false, reason = "卡号长度不能超过 12 位" });

            using (var db = SqlAccess.Open())
            {
                var ownerId = CardBiz.CardOwner(db, no, personId);
                if (ownerId > 0)
                {
                    var owner = db.Scalar("SELECT Person_Name FROM dbo.ST_Person WHERE Person_ID = @id", SqlSession.P("@id", ownerId)) as string;
                    return BsApi.Ok(new { cardNo = no, available = false, reason = "卡号已被 " + owner + " 使用", ownerId });
                }
                if (CardBiz.IsCardDisabled(db, no))
                    return BsApi.Ok(new { cardNo = no, available = false, reason = "卡号已禁用，禁止开户" });
                if (CardBiz.IsCashierCard(db, no))
                    return BsApi.Ok(new { cardNo = no, available = false, reason = "该卡号已作为出纳卡使用" });

                var black = CardBiz.BlacklistedSince(db, no, CardBiz.ConfigInt(db, "Card.BlackDays", 182));
                return BsApi.Ok(new
                {
                    cardNo = no,
                    available = true,
                    reason = black == null ? string.Empty : "该卡号存在于黑名单，请确认后继续",
                    blacklisted = black != null,
                    blackDate = black,
                });
            }
        }

        /// <summary>POST api/card/accounts/open：开户（单事务八步）。</summary>
        [HttpPost]
        [Route("open")]
        [BsRequire("card:accountOpen:open")]
        public IHttpActionResult Open([FromBody] CardOpenRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var userNo = BsIdentity.CurrentUserNo();
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized("未登录或令牌已过期");

            var cardNo = (request.CardNo ?? string.Empty).Trim();
            var cardSn = (request.CardSn ?? string.Empty).Trim();
            var typeNo = CardBiz.NormalizeTypeNo(request.TypeNo);
            var mainFund = request.MainFund ?? 0m;
            var smallFund = request.SmallFund ?? 0m;

            if (request.PersonId <= 0) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "请选择人员");
            if (typeNo.Length == 0) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "请选择帐户类别");
            // 允许不填卡号建立虚拟账户（人员档案便捷开户、导入自动开户与 CS 虚拟账户口径一致）；填了则不超过 12 位
            if (cardNo.Length > 12)
                return BsApi.Fail(HttpStatusCode.BadRequest, "40008", "卡号长度不能超过 12 位");
            if (cardSn.Length > 12) return BsApi.Fail(HttpStatusCode.BadRequest, "40008", "卡号序列长度不能超过 12 位");

            string moneyError;
            if (!CardBiz.IsValidMoney(mainFund, false, out moneyError))
                return BsApi.Fail(HttpStatusCode.BadRequest, "40009", "主账户金额" + moneyError);
            if (!CardBiz.IsValidMoney(smallFund, false, out moneyError))
                return BsApi.Fail(HttpStatusCode.BadRequest, "40009", "小账户金额" + moneyError);
            string pwdError;
            if (!CardCrypto.IsValidPassword(request.Password, true, out pwdError))
                return BsApi.Fail(HttpStatusCode.BadRequest, "40012", pwdError);

            using (var db = SqlAccess.Open())
            {
                var previous = CardBiz.FindLogByRequest(db, request.RequestNo);
                if (previous != null && previous.personId == request.PersonId)
                {
                    var snapshot0 = CardBiz.Snapshot(db, previous.personId);
                    return BsApi.Ok(BuildOpenResult(previous.personId, snapshot0, previous.idKey), "重复提交，返回首次开户结果");
                }

                var person = db.QuerySingle<CardPersonLite>(@"
SELECT p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName, p.Is_Del AS isDel
  FROM dbo.ST_Person p WHERE p.Person_ID = @id", SqlSession.P("@id", request.PersonId));
                if (person == null) return BsApi.Fail((HttpStatusCode)422, "42201", "人员不存在或已注销");
                if (person.isDel == true) return BsApi.Fail((HttpStatusCode)422, "42201", "人员已注销，请先恢复后再开户");

                var cardType = db.QuerySingle<CardTypeLite>(@"
SELECT RTRIM(Type_No) AS typeNo, Type_Name AS typeName, ISNULL(Validity, 0) AS validity, ISNULL(Is_Del, 0) AS isDel
  FROM dbo.ST_CardType WHERE RTRIM(Type_No) = @no", SqlSession.P("@no", typeNo));
                if (cardType == null) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "帐户类别不存在");
                if (cardType.isDel == true) return BsApi.Fail(HttpStatusCode.BadRequest, "40010", "帐户类别已停用，请重新选择");

                // IC 卡的开户金额写在卡片上：开户必须同时开卡（卡号必填）；ID 卡允许开虚拟账户
                if (cardNo.Length == 0 && CardBiz.IsIcCardType(CardBiz.CardInfoCardType(db)))
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "账户信息登记的卡类型为 IC 卡，开户必须同时写入卡片（卡号不能为空）");

                // 卡序列号只对 IC 卡启用：账户信息登记的卡类型不是 IC 卡时不允许录入
                if (cardSn.Length > 0 && !CardBiz.IsIcCardType(CardBiz.CardInfoCardType(db)))
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40014", "账户信息登记的卡类型不是 IC 卡，不启用卡序列号");

                // ST_CardInfo 为全局单记录参数表，开户直接取该唯一记录，不按帐户类别匹配
                var info = db.QuerySingle<CardInfoLite>(@"
SELECT TOP 1 ISNULL(Card_Foregift, 0) AS foregift, ISNULL(Card_Charge, 0) AS charge,
       ISNULL(SmallAccount_Max, 0) AS smallAccountMax, ISNULL(Day_DelSysBlack, 182) AS blackDays
  FROM dbo.ST_CardInfo ORDER BY Card_Type");
                var warning = info == null ? "卡务参数尚未初始化，押金与卡费按 0 处理，请先在账户信息设置中配置" : null;
                var foregift = info == null ? 0m : (info.foregift ?? 0m);
                var charge = info == null ? 0m : (info.charge ?? 0m);
                var smallMax = info == null ? 0m : (info.smallAccountMax ?? 0m);

                if (smallFund > 0)
                {
                    // 小账户（电子钱包）只存在于 IC 卡；非 IC 卡不允许开户转入
                    if (!CardBiz.IsIcCardType(CardBiz.CardInfoCardType(db)))
                        return BsApi.Fail(HttpStatusCode.BadRequest, "40009", "账户信息登记的卡类型不是 IC 卡，不支持小账户金额");
                    if (smallMax <= 0)
                        return BsApi.Fail(HttpStatusCode.BadRequest, "40009", "卡务参数未设置小账户上限，不允许转入小账户");
                    if (smallFund > smallMax)
                        return BsApi.Fail(HttpStatusCode.BadRequest, "40009",
                            "小账户金额超过上限 " + smallMax.ToString("0.00", CultureInfo.InvariantCulture));
                }

                var validity = cardType.validity.HasValue && cardType.validity.Value > 0 ? cardType.validity.Value : 365;
                var validDate = CardRules.ParseDate(request.ValidDate) ?? DateTime.Today.AddDays(validity);
                if (validDate.Date < DateTime.Today)
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40011", "有效期不能早于开户当日");

                // 卡号相关校验只在填了卡号时执行；空卡号为虚拟账户，不参与占用/禁用/黑名单判断
                if (cardNo.Length > 0)
                {
                    var ownerId = CardBiz.CardOwner(db, cardNo, request.PersonId);
                    if (ownerId > 0) return BsApi.Fail(HttpStatusCode.Conflict, "40911", "卡号已被占用，请更换卡号");
                    if (CardBiz.IsCardDisabled(db, cardNo))
                        return BsApi.Fail(HttpStatusCode.Conflict, "40911", "卡号已禁用，禁止开户");

                    var blackDays = info == null ? 182 : (info.blackDays ?? 182);
                    var blackDate = CardBiz.BlacklistedSince(db, cardNo, blackDays);
                    if (blackDate != null && !request.ConfirmBlacklist)
                        return BsApi.Fail(HttpStatusCode.Conflict, "40911",
                            "该卡号在 " + blackDate.Value.ToString("yyyy-MM-dd") + " 进入黑名单，请确认后继续");
                }

                var encryptedPassword = string.IsNullOrWhiteSpace(request.Password) ? null : CardCrypto.EncryptPassword(request.Password);
                string encryptedCardNo = cardNo.Length == 0 ? null : CardCrypto.EncryptCardNo(cardNo);
                var supplyRemark = CardBiz.Config(db, "Card.Open.SupplyRemark", "开户充值");
                long logId = 0;

                db.Begin();
                try
                {
                    if (db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Card WITH (UPDLOCK, HOLDLOCK) WHERE Person_ID = @id",
                            SqlSession.P("@id", request.PersonId)) > 0)
                    {
                        db.Rollback();
                        return BsApi.Fail(HttpStatusCode.Conflict, "40909", "该人员已开户，请转入修改卡信息或换卡");
                    }
                    if (cardNo.Length > 0 && db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Person WITH (UPDLOCK, HOLDLOCK) WHERE Card_No = @no AND ISNULL(Is_Del, 0) = 0 AND Person_ID <> @id",
                            SqlSession.P("@no", cardNo), SqlSession.P("@id", request.PersonId)) > 0)
                    {
                        db.Rollback();
                        return BsApi.Fail(HttpStatusCode.Conflict, "40911", "卡号已被占用，请更换卡号");
                    }

                    db.Exec(@"
INSERT INTO dbo.ST_Card
    (Person_ID, Type_No, Card_Password, Card_NewDate, Card_ValidDate, Card_Foregift, Card_Charge,
     Card_Balance, Card_SmallBalance, Card_State, User_No, Subsidy_Fund, Update_Time, IC_Balance)
VALUES
    (@id, @typeNo, @pwd, GETDATE(), @valid, @foregift, @charge,
     @main, @small, 0, @user, 0, GETDATE(), @main)",
                        SqlSession.P("@id", request.PersonId),
                        SqlSession.P("@typeNo", typeNo),
                        SqlSession.P("@pwd", encryptedPassword),
                        SqlSession.P("@valid", validDate),
                        SqlSession.P("@foregift", foregift),
                        SqlSession.P("@charge", charge),
                        SqlSession.P("@main", mainFund),
                        SqlSession.P("@small", smallFund),
                        SqlSession.P("@user", userNo));

                    // 填了卡号才回写档案卡号与加密卡号；空卡号（虚拟账户）保留档案原有卡号
                    if (cardNo.Length > 0)
                        db.Exec(@"UPDATE dbo.ST_Person SET Card_No = @cardNo, Card_SN = @cardSn, C_PSD = @psd, update_time = GETDATE()
                                   WHERE Person_ID = @id",
                            SqlSession.P("@cardNo", cardNo),
                            SqlSession.P("@cardSn", cardSn.Length == 0 ? null : cardSn),
                            SqlSession.P("@psd", encryptedCardNo),
                            SqlSession.P("@id", request.PersonId));
                    else
                        db.Exec("UPDATE dbo.ST_Person SET update_time = GETDATE() WHERE Person_ID = @id",
                            SqlSession.P("@id", request.PersonId));

                    // Card_Balance 记录「充值前账户余额」，开户时账户尚未充值，因此为 0
                    db.Exec(@"INSERT INTO dbo.ST_SupplyFund (Person_ID, Supply_Fund, Card_Balance, User_No, Remark)
                              VALUES (@id, @fund, @balance, @user, @remark)",
                        SqlSession.P("@id", request.PersonId),
                        SqlSession.P("@fund", mainFund),
                        SqlSession.P("@balance", 0m),
                        SqlSession.P("@user", userNo),
                        SqlSession.P("@remark", supplyRemark));

                    if (smallFund > 0)
                    {
                        db.Exec(@"INSERT INTO dbo.ST_TransferAccount (Person_ID, Transfer_Date, Transfer_Fund, Card_Balance, User_No, Remark)
                                  VALUES (@id, GETDATE(), @fund, @balance, @user, @remark)",
                            SqlSession.P("@id", request.PersonId),
                            SqlSession.P("@fund", smallFund),
                            SqlSession.P("@balance", mainFund),
                            SqlSession.P("@user", userNo),
                            SqlSession.P("@remark", "开户转入小账户"));

                        db.Exec(@"UPDATE dbo.ST_Card
                                     SET Card_Balance = ISNULL(Card_Balance, 0) - @small,
                                         IC_Balance = ISNULL(IC_Balance, 0) - @small,
                                         Update_Time = GETDATE()
                                   WHERE Person_ID = @id",
                            SqlSession.P("@small", smallFund), SqlSession.P("@id", request.PersonId));
                    }

                    CardBiz.TouchExt(db, request.PersonId, cardNo, "OPEN", userNo, null, null, null);
                    logId = CardBiz.WriteLog(db, new CardLogEntry
                    {
                        PersonId = request.PersonId,
                        CardNo = cardNo,
                        OpType = "OPEN",
                        AfterState = CardState.Normal,
                        Balance = mainFund - smallFund,
                        SmallBalance = smallFund,
                        Foregift = foregift,
                        Charge = charge,
                        RequestNo = request.RequestNo,
                        Source = "WEB",
                        OpUser = userNo,
                        ClientIp = ClientIp(),
                        Remark = CardBiz.Cut(request.Remark, 200) ?? "开户",
                    });

                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    BsAudit.Log("card-account", "open", "card", request.PersonId.ToString(CultureInfo.InvariantCulture),
                        null, request, false, ex.Message);
                    if (ex.Message.IndexOf("IX_BS_CardLog_Request", StringComparison.OrdinalIgnoreCase) >= 0)
                        return BsApi.Fail(HttpStatusCode.Conflict, "40913", "该请求已处理，请勿重复提交");
                    return BsApi.ServerError("开户失败：" + ex.Message);
                }

                var snapshot = CardBiz.Snapshot(db, request.PersonId);
                var result = BuildOpenResult(request.PersonId, snapshot, logId);
                BsAudit.Log("card-account", "open", "card", request.PersonId.ToString(CultureInfo.InvariantCulture),
                    null, new { cardNo, typeNo, mainFund, smallFund, foregift, charge, validDate });

                if (!string.IsNullOrEmpty(warning)) return BsApi.Ok(result, "开户成功。" + warning);
                return BsApi.Ok(result, "开户成功");
            }
        }

        /// <summary>
        /// POST api/card/accounts/{personId}/issue-card：开卡。
        /// 为「已开户但未填卡号」的虚拟账户绑定实体卡号；只回写 ST_Person 卡号/序列号/加密卡号，
        /// 不动 ST_Card 余额、类别与流水（开户时已建立）。已开卡人员请走换卡与补卡。
        /// </summary>
        [HttpPost]
        [Route("{personId:int}/issue-card")]
        [BsRequire("card:accountOpen:open")]
        public IHttpActionResult IssueCard(int personId, [FromBody] CardIssueRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var userNo = BsIdentity.CurrentUserNo();
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized("未登录或令牌已过期");

            var cardNo = (request.CardNo ?? string.Empty).Trim();
            var cardSn = (request.CardSn ?? string.Empty).Trim();

            if (personId <= 0) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "请选择人员");
            if (cardNo.Length == 0) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "请填写卡号");
            if (cardNo.Length > 12) return BsApi.Fail(HttpStatusCode.BadRequest, "40008", "卡号长度不能超过 12 位");
            if (cardSn.Length > 12) return BsApi.Fail(HttpStatusCode.BadRequest, "40008", "卡号序列长度不能超过 12 位");
            string pwdError;
            if (!CardCrypto.IsValidPassword(request.Password, true, out pwdError))
                return BsApi.Fail(HttpStatusCode.BadRequest, "40012", pwdError);

            using (var db = SqlAccess.Open())
            {
                // 幂等：同一 requestNo 返回首次结果，不重复写审计
                var previous = CardBiz.FindLogByRequest(db, request.RequestNo);
                if (previous != null && previous.personId == personId)
                {
                    var snapshot0 = CardBiz.Snapshot(db, previous.personId);
                    return BsApi.Ok(BuildOpenResult(previous.personId, snapshot0, previous.idKey), "重复提交，返回首次开卡结果");
                }

                var person = db.QuerySingle<CardPersonLite>(@"
SELECT p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName, p.Is_Del AS isDel
  FROM dbo.ST_Person p WHERE p.Person_ID = @id", SqlSession.P("@id", personId));
                if (person == null) return BsApi.Fail((HttpStatusCode)422, "42201", "人员不存在或已注销");
                if (person.isDel == true) return BsApi.Fail((HttpStatusCode)422, "42201", "人员已注销，请先恢复后再开卡");

                if (db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Card WHERE Person_ID = @id", SqlSession.P("@id", personId)) == 0)
                    return BsApi.Fail((HttpStatusCode)422, "42202", "该人员尚未开户，请先开户后再开卡");

                var oldCardNo = db.Scalar("SELECT Card_No FROM dbo.ST_Person WHERE Person_ID = @id", SqlSession.P("@id", personId)) as string ?? string.Empty;
                if (oldCardNo.Trim().Length > 0)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40909", "该人员已开卡，如需更换卡号请走换卡与补卡");

                if (cardSn.Length > 0 && !CardBiz.IsIcCardType(CardBiz.CardInfoCardType(db)))
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40014", "账户信息登记的卡类型不是 IC 卡，不启用卡序列号");

                var info = db.QuerySingle<CardInfoLite>(@"
SELECT TOP 1 ISNULL(Card_Foregift, 0) AS foregift, ISNULL(Card_Charge, 0) AS charge,
       ISNULL(SmallAccount_Max, 0) AS smallAccountMax, ISNULL(Day_DelSysBlack, 182) AS blackDays
  FROM dbo.ST_CardInfo ORDER BY Card_Type");

                var ownerId = CardBiz.CardOwner(db, cardNo, personId);
                if (ownerId > 0) return BsApi.Fail(HttpStatusCode.Conflict, "40911", "卡号已被占用，请更换卡号");
                if (CardBiz.IsCardDisabled(db, cardNo)) return BsApi.Fail(HttpStatusCode.Conflict, "40911", "卡号已禁用，禁止开卡");
                if (CardBiz.IsCashierCard(db, cardNo)) return BsApi.Fail(HttpStatusCode.Conflict, "40911", "该卡号为出纳卡，禁止绑定到个人账户");
                var blackDays = info == null ? 182 : (info.blackDays ?? 182);
                var blackDate = CardBiz.BlacklistedSince(db, cardNo, blackDays);
                if (blackDate != null && !request.ConfirmBlacklist)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40911",
                        "该卡号在 " + blackDate.Value.ToString("yyyy-MM-dd") + " 进入黑名单，请确认后继续");

                var encryptedCardNo = CardCrypto.EncryptCardNo(cardNo);
                string encryptedPassword = string.IsNullOrWhiteSpace(request.Password) ? null : CardCrypto.EncryptPassword(request.Password);
                long logId = 0;

                db.Begin();
                try
                {
                    if (db.ScalarInt(@"SELECT COUNT(1) FROM dbo.ST_Person WITH (UPDLOCK, HOLDLOCK)
                                        WHERE RTRIM(ISNULL(Card_No, '')) = @no AND ISNULL(Is_Del, 0) = 0 AND Person_ID <> @id",
                            SqlSession.P("@no", cardNo), SqlSession.P("@id", personId)) > 0)
                    {
                        db.Rollback();
                        return BsApi.Fail(HttpStatusCode.Conflict, "40911", "卡号已被占用，请更换卡号");
                    }
                    var affected = db.Exec(@"UPDATE dbo.ST_Person WITH (UPDLOCK, HOLDLOCK)
                                                SET Card_No = @cardNo, Card_SN = @cardSn, C_PSD = @psd, update_time = GETDATE()
                                              WHERE Person_ID = @id AND RTRIM(ISNULL(Card_No, '')) = ''",
                            SqlSession.P("@cardNo", cardNo),
                            SqlSession.P("@cardSn", cardSn.Length == 0 ? null : cardSn),
                            SqlSession.P("@psd", encryptedCardNo),
                            SqlSession.P("@id", personId));
                    if (affected == 0)
                    {
                        db.Rollback();
                        return BsApi.Fail(HttpStatusCode.Conflict, "40909", "该人员已开卡或状态已变更，请刷新后重试");
                    }

                    if (encryptedPassword != null)
                        db.Exec("UPDATE dbo.ST_Card SET Card_Password = @pwd, Update_Time = GETDATE() WHERE Person_ID = @id",
                            SqlSession.P("@pwd", encryptedPassword), SqlSession.P("@id", personId));

                    CardBiz.TouchExt(db, personId, cardNo, "ISSUE", userNo, null, null, null);
                    logId = CardBiz.WriteLog(db, new CardLogEntry
                    {
                        PersonId = personId,
                        CardNo = cardNo,
                        NewCardNo = cardNo,
                        OpType = "ISSUE",
                        AfterState = CardState.Normal,
                        RequestNo = request.RequestNo,
                        Source = "WEB",
                        OpUser = userNo,
                        ClientIp = ClientIp(),
                        Remark = CardBiz.Cut(request.Remark, 200) ?? "虚拟账户开卡",
                    });
                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    BsAudit.Log("card-account", "issue", "card", personId.ToString(CultureInfo.InvariantCulture),
                        null, request, false, ex.Message);
                    if (ex.Message.IndexOf("IX_BS_CardLog_Request", StringComparison.OrdinalIgnoreCase) >= 0)
                        return BsApi.Fail(HttpStatusCode.Conflict, "40913", "该请求已处理，请勿重复提交");
                    return BsApi.ServerError("开卡失败：" + ex.Message);
                }

                var snapshot = CardBiz.Snapshot(db, personId);
                var result = BuildOpenResult(personId, snapshot, logId);
                BsAudit.Log("card-account", "issue", "card", personId.ToString(CultureInfo.InvariantCulture),
                    null, new { cardNo, cardSn, passwordChanged = encryptedPassword != null });

                return BsApi.Ok(result, "开卡成功");
            }
        }

        /// <summary>GET api/card/accounts/{personId}：账户与卡详情。</summary>
        [HttpGet]
        [Route("{personId:int}")]
        [BsRequire("card:accountOpen:view")]
        public IHttpActionResult Detail(int personId)
        {
            using (var db = SqlAccess.Open())
            {
                var row = db.QuerySingle<CardAccountRow>(AccountSelect + " WHERE c.Person_ID = @id", SqlSession.P("@id", personId));
                if (row == null) return BsApi.Fail(HttpStatusCode.NotFound, "40914", "该人员尚未开户");

                row.cardStateText = CardState.Text(row.cardState);
                row.allowedActions = CardState.AllowedActions(row.cardState);
                DateTime? lastLock;
                DateTime? lastUnlock;
                LastLockTimes(db, personId, out lastLock, out lastUnlock);
                row.lastLockTime = lastLock;
                row.lastUnlockTime = lastUnlock;
                row.pwdConfigured = string.IsNullOrWhiteSpace(row.cardPassword) ? 0 : 1;
                row.cardPassword = null;
                return BsApi.Ok(row);
            }
        }

        /// <summary>PUT api/card/accounts/{personId}：修改帐户类别、有效期与密码，不动余额。</summary>
        [HttpPut]
        [Route("{personId:int}")]
        [BsRequire("card:accountOpen:update")]
        public IHttpActionResult UpdateCard(int personId, [FromBody] CardUpdateRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var userNo = BsIdentity.CurrentUserNo();
            using (var db = SqlAccess.Open())
            {
                var before = CardBiz.Snapshot(db, personId);
                if (before == null) return BsApi.Fail(HttpStatusCode.NotFound, "40914", "该人员尚未开户");

                var typeNo = string.IsNullOrWhiteSpace(request.TypeNo)
                    ? CardBiz.NormalizeTypeNo(before.typeNo)
                    : CardBiz.NormalizeTypeNo(request.TypeNo);
                var cardType = db.QuerySingle<CardTypeLite>(@"
SELECT RTRIM(Type_No) AS typeNo, Type_Name AS typeName, ISNULL(Validity, 0) AS validity, ISNULL(Is_Del, 0) AS isDel
  FROM dbo.ST_CardType WHERE RTRIM(Type_No) = @no", SqlSession.P("@no", typeNo));
                if (cardType == null) return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "帐户类别不存在");
                if (cardType.isDel == true) return BsApi.Fail(HttpStatusCode.BadRequest, "40010", "帐户类别已停用，请重新选择");

                string pwdError;
                if (!CardCrypto.IsValidPassword(request.Password, true, out pwdError))
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40012", pwdError);

                var validDate = CardRules.ParseDate(request.ValidDate) ?? before.validDate ?? DateTime.Today;
                if (validDate.Date < DateTime.Today)
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40011", "有效期不能早于今天");

                var typeChanged = !string.Equals(CardBiz.NormalizeTypeNo(before.typeNo), typeNo, StringComparison.Ordinal);
                if (typeChanged && !request.ConfirmTypeChange)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40910", "帐户类别变更会影响消费限额与补贴规则，请确认后提交");

                var pwd = string.IsNullOrWhiteSpace(request.Password) ? null : CardCrypto.EncryptPassword(request.Password);

                db.Begin();
                try
                {
                    db.Exec(@"UPDATE dbo.ST_Card
                                 SET Type_No = @typeNo, Card_ValidDate = @valid,
                                     Card_Password = CASE WHEN @pwd IS NULL THEN Card_Password ELSE @pwd END,
                                     Update_Time = GETDATE()
                               WHERE Person_ID = @id",
                        SqlSession.P("@typeNo", typeNo), SqlSession.P("@valid", validDate),
                        SqlSession.P("@pwd", pwd), SqlSession.P("@id", personId));

                    CardBiz.TouchExt(db, personId, before.cardNo, "UPDATE", userNo, null, null, null);
                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    BsAudit.Log("card-account", "update", "card", personId.ToString(CultureInfo.InvariantCulture), before, request, false, ex.Message);
                    return BsApi.ServerError("修改卡信息失败：" + ex.Message);
                }

                var after = CardBiz.Snapshot(db, personId);
                BsAudit.Log("card-account", "update", "card", personId.ToString(CultureInfo.InvariantCulture), before, after);
                return BsApi.Ok(new { personId, typeNo, validDate, typeChanged }, "卡信息已保存");
            }
        }

        /// <summary>GET api/card/accounts/{personId}/refund-preview：退款试算（服务端口径）。</summary>
        [HttpGet]
        [Route("{personId:int}/refund-preview")]
        [BsRequire("card:accountOpen:view")]
        public IHttpActionResult RefundPreview(int personId)
        {
            using (var db = SqlAccess.Open())
            {
                var snapshot = CardBiz.Snapshot(db, personId);
                if (snapshot == null) return BsApi.Fail(HttpStatusCode.NotFound, "40914", "该人员尚未开户");

                var balance = snapshot.balance ?? 0m;
                var small = snapshot.smallBalance ?? 0m;
                var foregift = snapshot.foregift ?? 0m;
                var charge = snapshot.charge ?? 0m;
                var refund = balance + small + foregift;
                // 补贴余额（ST_Card.Subsidy_Fund）由消费子系统发放，不参与退款计算；
                // 该功能暂不启用，试算结果不再返回，避免柜面误以为补贴可退。
                var cardType = CardBiz.CardInfoCardType(db);

                return BsApi.Ok(new
                {
                    personId,
                    personNo = snapshot.personNo,
                    personName = snapshot.personName,
                    deptName = snapshot.deptName,
                    cardNo = snapshot.cardNo,
                    typeNo = snapshot.typeNo,
                    typeName = snapshot.typeName,
                    cardState = snapshot.cardState,
                    cardStateText = CardState.Text(snapshot.cardState),
                    balance,
                    smallBalance = small,
                    foregift,
                    charge,
                    icBalance = snapshot.icBalance ?? 0m,
                    cardType,
                    isIcCard = CardBiz.IsIcCardType(cardType),
                    refundFund = refund,
                    dbFund = refund,
                    newDate = snapshot.newDate,
                    validDate = snapshot.validDate,
                    chargeNote = "卡费只登记不退还，界面标注为「卡费不退，仅登记」",
                    newUserNo = snapshot.cardUserNo,
                });
            }
        }

        /// <summary>POST api/card/accounts/{personId}/close：销户（退款、销卡记录、卡号黑名单、删除账户）。</summary>
        [HttpPost]
        [Route("{personId:int}/close")]
        [BsRequire("card:accountOpen:close")]
        public IHttpActionResult Close(int personId, [FromBody] CardCloseRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var userNo = BsIdentity.CurrentUserNo();
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized("未登录或令牌已过期");

            using (var db = SqlAccess.Open())
            {
                var previous = CardBiz.FindLogByRequest(db, request.RequestNo);
                if (previous != null && previous.personId == personId)
                    return BsApi.Ok(new
                    {
                        deleteCardId = previous.idKey,
                        takeFundId = (long?)null,
                        refundFund = previous.refundAmount ?? 0m,
                        backFund = 0m,
                        factFund = previous.refundAmount ?? 0m,
                        balanceAdjust = 0m,
                        duplicate = true,
                    }, "重复提交，返回首次销户结果");

                var snapshot = CardBiz.Snapshot(db, personId);
                if (snapshot == null) return BsApi.Fail(HttpStatusCode.NotFound, "40914", "该人员尚未开户或已销户");

                var state = snapshot.cardState ?? 0;
                if (state != CardState.Normal && state != CardState.Lost && state != CardState.Frozen)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40910", "卡状态不允许销户");
                if (state == CardState.Lost && !request.ConfirmLost)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40910", "该卡处于挂失状态，请确认后再销户");

                if (CardBiz.ConfigInt(db, "Card.Close.CheckInflight", 1) == 1)
                {
                    var inflight = CardBiz.InflightConsume(db, personId, 24);
                    if (inflight > 0)
                        return BsApi.Fail(HttpStatusCode.Conflict, "40915",
                            "存在 " + inflight.ToString(CultureInfo.InvariantCulture) + " 条在途消费记录，请稍后重试");
                }

                if (!string.Equals((request.ConfirmText ?? string.Empty).Trim(), "确认销户", StringComparison.Ordinal))
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40013", "请输入确认短语「确认销户」");
                if (!request.Confirmed) return BsApi.Fail(HttpStatusCode.BadRequest, "40013", "请勾选「已核对退款金额」");
                if (string.IsNullOrWhiteSpace(request.VoucherNo))
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40013", "请录入退款凭证号");

                var balance = snapshot.balance ?? 0m;
                var small = snapshot.smallBalance ?? 0m;
                var foregift = snapshot.foregift ?? 0m;
                var charge = snapshot.charge ?? 0m;
                var dbFund = balance + small + foregift;

                // 读卡值优先，但只对 IC 卡有效：非 IC 卡无卡内余额概念，一律以库值为准，
                // 忽略前端传入的读卡值，避免把手工填写的数字当成真实退款依据。
                var useReadCard = request.ReadCardBalance != null && CardBiz.IsIcCardType(CardBiz.CardInfoCardType(db));
                var refund = useReadCard ? request.ReadCardBalance.Value + small + foregift : dbFund;
                if (refund < 0) return BsApi.Fail(HttpStatusCode.BadRequest, "40009", "退款金额不能为负数");
                if (request.RefundFund != null && decimal.Round(request.RefundFund.Value, 2) != decimal.Round(refund, 2))
                    return BsApi.Fail(HttpStatusCode.Conflict, "40916",
                        "退款金额已变化（当前应为 " + refund.ToString("0.00", CultureInfo.InvariantCulture) + "），请重新试算");

                var adjust = dbFund - refund;
                var newUserNo = string.IsNullOrWhiteSpace(snapshot.cardUserNo) ? userNo : snapshot.cardUserNo.Trim();
                var remark = BuildCloseRemark(request);
                long deleteCardId = 0;
                long takeFundId = 0;

                db.Begin();
                try
                {
                    var affected = db.Exec("UPDATE dbo.ST_Card SET Update_Time = GETDATE() WHERE Person_ID = @id AND ISNULL(Card_State, 0) = @state",
                        SqlSession.P("@id", personId), SqlSession.P("@state", state));
                    if (affected == 0)
                    {
                        db.Rollback();
                        return BsApi.Fail(HttpStatusCode.Conflict, "40910", "卡状态已变化，请刷新后重试");
                    }

                    if (request.HasCard && !request.DeletePerson)
                    {
                        takeFundId = Convert.ToInt64(db.Scalar(@"
INSERT INTO dbo.ST_TakeFund (Person_ID, Take_Date, Take_Fund, Card_Balance, User_No, Remark)
OUTPUT INSERTED.ID_KEY
VALUES (@id, GETDATE(), @fund, @balance, @user, @remark)",
                            SqlSession.P("@id", personId), SqlSession.P("@fund", refund),
                            SqlSession.P("@balance", balance), SqlSession.P("@user", userNo),
                            SqlSession.P("@remark", "注销卡号退金额")) ?? 0L, CultureInfo.InvariantCulture);
                    }

                    deleteCardId = Convert.ToInt64(db.Scalar(@"
INSERT INTO dbo.ST_DeleteCard
    (Person_ID, New_Date, Del_Date, Card_No, Back_Fund, Fact_Fund, Back_SmallFund, Back_Foregift,
     Card_Charge, User_No, New_User_No, Remark)
OUTPUT INSERTED.ID_KEY
VALUES
    (@id, @newDate, GETDATE(), @cardNo, @backFund, @factFund, @small, @foregift,
     @charge, @user, @newUser, @remark)",
                        SqlSession.P("@id", personId),
                        SqlSession.P("@newDate", snapshot.newDate ?? DateTime.Now),
                        SqlSession.P("@cardNo", CardBiz.Cut(snapshot.cardNo, 12) ?? string.Empty),
                        SqlSession.P("@backFund", request.HasCard && !request.DeletePerson ? 0m : refund),
                        SqlSession.P("@factFund", refund),
                        SqlSession.P("@small", small),
                        SqlSession.P("@foregift", foregift),
                        SqlSession.P("@charge", charge),
                        SqlSession.P("@user", userNo),
                        SqlSession.P("@newUser", newUserNo),
                        SqlSession.P("@remark", CardBiz.Cut(remark, 50))) ?? 0L, CultureInfo.InvariantCulture);

                    if (adjust != 0m) WriteBalanceAdjust(db, personId, adjust);

                    if (!request.HasCard && !string.IsNullOrWhiteSpace(snapshot.cardNo))
                    {
                        db.Exec(@"INSERT INTO dbo.ST_BlackPerson (Person_ID, Card_No, Del_Date, Remark)
                                  VALUES (@id, @cardNo, GETDATE(), @remark)",
                            SqlSession.P("@id", personId),
                            SqlSession.P("@cardNo", CardBiz.Cut(snapshot.cardNo, 12)),
                            SqlSession.P("@remark", CardBiz.Cut(CardBiz.Config(db, "Card.Close.BlackRemark", "销卡产生"), 50)));
                    }

                    db.Exec("DELETE FROM dbo.ST_Card WHERE Person_ID = @id", SqlSession.P("@id", personId));
                    db.Exec("UPDATE dbo.ST_Person SET Card_No = '', Card_SN = NULL, update_time = GETDATE() WHERE Person_ID = @id",
                        SqlSession.P("@id", personId));

                    if (request.DeletePerson)
                        db.Exec("UPDATE dbo.ST_Person SET Is_Del = 1, update_time = GETDATE() WHERE Person_ID = @id",
                            SqlSession.P("@id", personId));

                    CardBiz.TouchExt(db, personId, snapshot.cardNo, "CLOSE", userNo, "CLOSE",
                        CardBiz.Cut(request.RefundMode, 20), DateTime.Now);
                    CardBiz.WriteLog(db, new CardLogEntry
                    {
                        PersonId = personId,
                        CardNo = snapshot.cardNo,
                        OpType = "CLOSE",
                        BeforeState = state,
                        AfterState = null,
                        Balance = 0m,
                        SmallBalance = 0m,
                        Foregift = foregift,
                        Charge = charge,
                        RefundAmount = refund,
                        RequestNo = request.RequestNo,
                        Source = "WEB",
                        OpUser = userNo,
                        ClientIp = ClientIp(),
                        Remark = CardBiz.Cut(remark, 200),
                        Ext1 = CardBiz.Cut(request.VoucherNo, 100),
                        Ext2 = request.DeletePerson ? "销卡并销户" : "销卡不销户",
                    });

                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    BsAudit.Log("card-account", "close", "card", personId.ToString(CultureInfo.InvariantCulture),
                        snapshot, request, false, ex.Message);
                    return BsApi.ServerError("销户失败：" + ex.Message);
                }

                BsAudit.Log("card-account", "close", "card", personId.ToString(CultureInfo.InvariantCulture),
                    snapshot, new { refund, deletePerson = request.DeletePerson, hasCard = request.HasCard, deleteCardId });

                return BsApi.Ok(new
                {
                    deleteCardId,
                    takeFundId = takeFundId == 0 ? (long?)null : takeFundId,
                    refundFund = refund,
                    backFund = request.HasCard && !request.DeletePerson ? 0m : refund,
                    factFund = refund,
                    balanceAdjust = adjust,
                    cardNo = snapshot.cardNo,
                    personName = snapshot.personName,
                    deletePerson = request.DeletePerson,
                }, request.DeletePerson ? "销户完成，人员已同步注销" : "销卡完成，人员档案保留");
            }
        }

        /// <summary>GET api/card/accounts/close-records：销卡记录查询（支持按部门、销卡时间区间）。</summary>
        [HttpGet]
        [Route("close-records")]
        [BsRequire("card:accountOpen:view")]
        public IHttpActionResult CloseRecords(string keyword = null, string from = null, string to = null,
            int? deptId = null, bool includeChildren = true, int page = 1, int pageSize = 20)
        {
            page = CardRules.ClampPage(page);
            pageSize = CardRules.ClampPageSize(pageSize, 20);
            if (pageSize > 100) pageSize = 100;

            using (var db = SqlAccess.Open())
            {
                var parameters = new List<SqlParameter>();
                var where = new List<string>();
                where.Add("1 = 1");
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    where.Add("(p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR d.Card_No LIKE @kw)");
                    parameters.Add(SqlSession.P("@kw", "%" + keyword.Trim() + "%"));
                }
                var deptFiltered = AppendDeptFilter(db, where, parameters, deptId, includeChildren);
                var fromDate = CardRules.ParseDate(from);
                if (fromDate != null)
                {
                    where.Add("d.Del_Date >= @from");
                    parameters.Add(SqlSession.P("@from", fromDate.Value.Date));
                }
                var toDate = CardRules.ParseDate(to);
                if (toDate != null)
                {
                    where.Add("d.Del_Date < @to");
                    parameters.Add(SqlSession.P("@to", toDate.Value.Date.AddDays(1)));
                }
                var filter = string.Join(" AND ", where);
                var deptJoin = deptFiltered ? "LEFT JOIN dbo.ST_Department dep ON dep.Dept_ID = p.Dept_ID " : string.Empty;

                var total = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.ST_DeleteCard d LEFT JOIN dbo.ST_Person p ON p.Person_ID = d.Person_ID " +
                    deptJoin + "WHERE " + filter, parameters.ToArray());
                parameters.Add(SqlSession.P("@offset", (page - 1) * pageSize));
                parameters.Add(SqlSession.P("@size", pageSize));

                var items = db.Query<CardCloseRecordRow>(@"
SELECT * FROM (
    SELECT d.ID_KEY AS idKey, d.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
           dep.Dept_Name AS deptName,
           d.Card_No AS cardNo, d.New_Date AS newDate, d.Del_Date AS delDate,
           d.Back_Fund AS backFund, d.Fact_Fund AS factFund, d.Back_SmallFund AS backSmallFund,
           d.Back_Foregift AS backForegift, d.Card_Charge AS cardCharge,
           d.User_No AS userNo, d.New_User_No AS newUserNo, d.Remark AS remark,
           ROW_NUMBER() OVER (ORDER BY d.Del_Date DESC, d.ID_KEY DESC) AS RowNum
      FROM dbo.ST_DeleteCard d
      LEFT JOIN dbo.ST_Person p ON p.Person_ID = d.Person_ID
      LEFT JOIN dbo.ST_Department dep ON dep.Dept_ID = p.Dept_ID
     WHERE " + filter + @"
) t WHERE t.RowNum > @offset AND t.RowNum <= @offset + @size ORDER BY t.RowNum", parameters.ToArray());

                return BsApi.Ok(new { total, items });
            }
        }

        /// <summary>GET api/card/accounts/close-records/export：按销卡时间区间导出销卡记录 xlsx。</summary>
        [HttpGet]
        [Route("close-records/export")]
        [BsRequire("card:accountOpen:view")]
        public IHttpActionResult ExportCloseRecords(string keyword = null, string from = null, string to = null,
            int? deptId = null, bool includeChildren = true)
        {
            const int limit = 20000;
            using (var db = SqlAccess.Open())
            {
                var parameters = new List<SqlParameter>();
                var where = new List<string>();
                where.Add("1 = 1");
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    where.Add("(p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR d.Card_No LIKE @kw)");
                    parameters.Add(SqlSession.P("@kw", "%" + keyword.Trim() + "%"));
                }
                AppendDeptFilter(db, where, parameters, deptId, includeChildren);
                var fromDate = CardRules.ParseDate(from);
                if (fromDate != null)
                {
                    where.Add("d.Del_Date >= @from");
                    parameters.Add(SqlSession.P("@from", fromDate.Value.Date));
                }
                var toDate = CardRules.ParseDate(to);
                if (toDate != null)
                {
                    where.Add("d.Del_Date < @to");
                    parameters.Add(SqlSession.P("@to", toDate.Value.Date.AddDays(1)));
                }
                var filter = string.Join(" AND ", where);

                var rows = db.Query<CardCloseRecordRow>(@"
SELECT d.ID_KEY AS idKey, d.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
       dep.Dept_Name AS deptName,
       d.Card_No AS cardNo, d.New_Date AS newDate, d.Del_Date AS delDate,
       d.Back_Fund AS backFund, d.Fact_Fund AS factFund, d.Back_SmallFund AS backSmallFund,
       d.Back_Foregift AS backForegift, d.Card_Charge AS cardCharge,
       d.User_No AS userNo, d.New_User_No AS newUserNo, d.Remark AS remark
  FROM dbo.ST_DeleteCard d
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = d.Person_ID
  LEFT JOIN dbo.ST_Department dep ON dep.Dept_ID = p.Dept_ID
 WHERE " + filter + @"
 ORDER BY d.Del_Date DESC, d.ID_KEY DESC", parameters.ToArray());
                if (rows.Count > limit) return BsApi.BadRequest("导出上限 " + limit + " 行，请缩小查询范围");

                var table = new List<string[]>();
                table.Add(new[]
                {
                    "销卡时间", "人员编号", "姓名", "部门", "卡号", "开户时间", "押金退还", "小账户退还",
                    "卡费", "实退金额", "操作员", "复核人", "备注",
                });
                foreach (var row in rows)
                {
                    table.Add(new[]
                    {
                        row.delDate == null ? string.Empty : row.delDate.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                        row.personNo ?? string.Empty,
                        row.personName ?? string.Empty,
                        row.deptName ?? string.Empty,
                        row.cardNo ?? string.Empty,
                        row.newDate == null ? string.Empty : row.newDate.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                        (row.backForegift ?? 0m).ToString("0.00", CultureInfo.InvariantCulture),
                        (row.backSmallFund ?? 0m).ToString("0.00", CultureInfo.InvariantCulture),
                        (row.cardCharge ?? 0m).ToString("0.00", CultureInfo.InvariantCulture),
                        (row.factFund ?? 0m).ToString("0.00", CultureInfo.InvariantCulture),
                        row.userNo ?? string.Empty,
                        row.newUserNo ?? string.Empty,
                        row.remark ?? string.Empty,
                    });
                }

                var bytes = CardXlsx.Build("销卡记录", table, null);
                BsAudit.Log("card-account", "export-close", "card", null, null, new { total = rows.Count, keyword, from, to, deptId });
                return ResponseMessage(FileContent(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    "close-records_" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".xlsx"));
            }
        }

        /// <summary>GET api/card/accounts/close-records/{id}：销卡记录详情。</summary>
        [HttpGet]
        [Route("close-records/{id:long}")]
        [BsRequire("card:accountOpen:view")]
        public IHttpActionResult CloseRecord(long id)
        {
            using (var db = SqlAccess.Open())
            {
                var row = db.QuerySingle<CardCloseRecordRow>(@"
SELECT d.ID_KEY AS idKey, d.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
       dep.Dept_Name AS deptName,
       d.Card_No AS cardNo, d.New_Date AS newDate, d.Del_Date AS delDate,
       d.Back_Fund AS backFund, d.Fact_Fund AS factFund, d.Back_SmallFund AS backSmallFund,
       d.Back_Foregift AS backForegift, d.Card_Charge AS cardCharge,
       d.User_No AS userNo, d.New_User_No AS newUserNo, d.Remark AS remark
  FROM dbo.ST_DeleteCard d
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = d.Person_ID
  LEFT JOIN dbo.ST_Department dep ON dep.Dept_ID = p.Dept_ID
 WHERE d.ID_KEY = @id", SqlSession.P("@id", id));
                if (row == null) return BsApi.NotFound("销卡记录不存在");
                return BsApi.Ok(row);
            }
        }

        /* ---------------- 内部方法 ---------------- */

        /// <summary>
        /// 部门过滤：deptId 为空时不加条件；includeChildren 时用 Dept_No 前缀匹配下级部门。
        /// 依赖调用方在 SQL 中以 dep 为别名关联 ST_Department。
        /// </summary>
        private static bool AppendDeptFilter(SqlSession db, List<string> where, List<SqlParameter> parameters,
            int? deptId, bool includeChildren)
        {
            if (deptId == null) return false;
            var deptNo = (db.Scalar("SELECT Dept_No FROM dbo.ST_Department WHERE Dept_ID = @id",
                SqlSession.P("@id", deptId.Value)) as string) ?? string.Empty;
            if (includeChildren && deptNo.Length > 0)
            {
                where.Add("(p.Dept_ID = @deptId OR dep.Dept_No LIKE @deptLike)");
                parameters.Add(SqlSession.P("@deptId", deptId.Value));
                parameters.Add(SqlSession.P("@deptLike", deptNo + "%"));
            }
            else
            {
                where.Add("p.Dept_ID = @deptId");
                parameters.Add(SqlSession.P("@deptId", deptId.Value));
            }
            return true;
        }

        private static string ClientIp()
        {
            var context = System.Web.HttpContext.Current;
            if (context == null || context.Request == null) return string.Empty;
            return context.Request.UserHostAddress ?? string.Empty;
        }

        private static object BuildOpenResult(int personId, CardSnapshotRow snapshot, long logId)
        {
            return new
            {
                personId,
                cardNo = snapshot == null ? null : snapshot.cardNo,
                cardSn = snapshot == null ? null : snapshot.cardSn,
                typeNo = snapshot == null ? null : snapshot.typeNo,
                typeName = snapshot == null ? null : snapshot.typeName,
                cardBalance = snapshot == null ? 0m : (snapshot.balance ?? 0m),
                smallBalance = snapshot == null ? 0m : (snapshot.smallBalance ?? 0m),
                foregift = snapshot == null ? 0m : (snapshot.foregift ?? 0m),
                charge = snapshot == null ? 0m : (snapshot.charge ?? 0m),
                validDate = snapshot == null ? (DateTime?)null : snapshot.validDate,
                cardState = snapshot == null ? (int?)null : snapshot.cardState,
                logId,
            };
        }

        private static void LastLockTimes(SqlSession db, int personId, out DateTime? lastLock, out DateTime? lastUnlock)
        {
            var lockValue = db.Scalar("SELECT TOP 1 Lock_Date FROM dbo.ST_LockCard WHERE Person_ID = @id ORDER BY Lock_Date DESC",
                SqlSession.P("@id", personId));
            var unlockValue = db.Scalar("SELECT TOP 1 UnLock_Date FROM dbo.ST_UnLockCard WHERE Person_ID = @id ORDER BY UnLock_Date DESC",
                SqlSession.P("@id", personId));
            lastLock = lockValue is DateTime ? (DateTime?)lockValue : null;
            lastUnlock = unlockValue is DateTime ? (DateTime?)unlockValue : null;
        }

        private static string BuildCloseRemark(CardCloseRequest request)
        {
            var mode = string.Equals(request.RefundMode, "TRANSFER", StringComparison.OrdinalIgnoreCase) ? "转账" : "现金";
            var text = "退款方式：" + mode;
            if (!string.IsNullOrWhiteSpace(request.VoucherNo)) text += "，凭证号：" + request.VoucherNo.Trim();
            if (!string.IsNullOrWhiteSpace(request.Remark)) text += "，" + request.Remark.Trim();
            return text;
        }

        private static void WriteBalanceAdjust(SqlSession db, int personId, decimal adjust)
        {
            if (db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_PersonAccount WHERE Person_ID = @id", SqlSession.P("@id", personId)) > 0)
            {
                db.Exec(@"UPDATE dbo.ST_PersonAccount
                             SET Back_Fund = ISNULL(Back_Fund, 0) + @adjust, Remark = 'FOR-DELETE-BALANCE'
                           WHERE Person_ID = @id",
                    SqlSession.P("@adjust", adjust), SqlSession.P("@id", personId));
            }
            else
            {
                db.Exec(@"INSERT INTO dbo.ST_PersonAccount
                            (Person_ID, Card_Foregift, Card_Charge, Supply_Fund, Subsidy_Fund, Take_Fund,
                             AlterCard_Fund, Transfer_Fund, Account_Balance, Back_Foregift, Back_Fund,
                             Back_SmallFund, EM_ConsumeFund, XF_ConsumeFund, Remark)
                          VALUES (@id, 0, 0, 0, 0, 0, 0, 0, 0, 0, @adjust, 0, 0, 0, 'FOR-DELETE-BALANCE')",
                    SqlSession.P("@id", personId), SqlSession.P("@adjust", adjust));
            }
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

    /* ---------------- 行与请求 ---------------- */

    public class CardAccountRow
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
        public string typeNo { get; set; }
        public string typeName { get; set; }
        public int? cardState { get; set; }
        public string cardStateText { get; set; }
        public string[] allowedActions { get; set; }
        public decimal? balance { get; set; }
        public decimal? smallBalance { get; set; }
        public decimal? subsidyFund { get; set; }
        public decimal? icBalance { get; set; }
        public decimal? foregift { get; set; }
        public decimal? charge { get; set; }
        public DateTime? newDate { get; set; }
        public DateTime? validDate { get; set; }
        public string cardUserNo { get; set; }
        public DateTime? updateTime { get; set; }
        public int? validity { get; set; }
        public decimal? minBalance { get; set; }
        public decimal? sfMaxFund { get; set; }
        public decimal? sfMaxDayFund { get; set; }
        public int? sfLimitTimes { get; set; }
        public decimal? maxIcFunds { get; set; }
        public int? smallDiscount { get; set; }
        public decimal? smallAccountMax { get; set; }
        public int? blackDays { get; set; }
        public string cardPassword { get; set; }
        public int pwdConfigured { get; set; }
        public DateTime? lastLockTime { get; set; }
        public DateTime? lastUnlockTime { get; set; }
    }

    public class CardPersonLite
    {
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public bool? isDel { get; set; }
    }

    public class CardTypeLite
    {
        public string typeNo { get; set; }
        public string typeName { get; set; }
        public int? validity { get; set; }
        public bool? isDel { get; set; }
    }

    public class CardInfoLite
    {
        public decimal? foregift { get; set; }
        public decimal? charge { get; set; }
        public decimal? smallAccountMax { get; set; }
        public int? blackDays { get; set; }
    }

    public class CardCloseRecordRow
    {
        public long idKey { get; set; }
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public string deptName { get; set; }
        public string cardNo { get; set; }
        public DateTime? newDate { get; set; }
        public DateTime? delDate { get; set; }
        public decimal? backFund { get; set; }
        public decimal? factFund { get; set; }
        public decimal? backSmallFund { get; set; }
        public decimal? backForegift { get; set; }
        public decimal? cardCharge { get; set; }
        public string userNo { get; set; }
        public string newUserNo { get; set; }
        public string remark { get; set; }
    }

    public class CardOpenRequest
    {
        public int PersonId { get; set; }
        public string TypeNo { get; set; }
        public string CardNo { get; set; }
        public string CardSn { get; set; }
        public string Password { get; set; }
        public string ValidDate { get; set; }
        public decimal? MainFund { get; set; }
        public decimal? SmallFund { get; set; }
        public bool ConfirmBlacklist { get; set; }
        public string Remark { get; set; }
        public string RequestNo { get; set; }
    }

    /// <summary>开卡请求：为已开户的虚拟账户绑定卡号，不动余额与流水。</summary>
    public class CardIssueRequest
    {
        public string CardNo { get; set; }
        public string CardSn { get; set; }
        public string Password { get; set; }
        public bool ConfirmBlacklist { get; set; }
        public string Remark { get; set; }
        public string RequestNo { get; set; }
    }

    public class CardUpdateRequest
    {
        public string TypeNo { get; set; }
        public string ValidDate { get; set; }
        public string Password { get; set; }
        public bool ConfirmTypeChange { get; set; }
    }

    public class CardCloseRequest
    {
        public decimal? RefundFund { get; set; }
        public decimal? ReadCardBalance { get; set; }
        public string RefundMode { get; set; }
        public string VoucherNo { get; set; }
        public bool DeletePerson { get; set; }
        public bool HasCard { get; set; } = true;
        public bool ConfirmLost { get; set; }
        public bool Confirmed { get; set; }
        public string ConfirmText { get; set; }
        public string Remark { get; set; }
        public string RequestNo { get; set; }
    }
}
