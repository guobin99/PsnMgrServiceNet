using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Card
{
    /// <summary>
    /// 账户类别设置：维护 ST_CardType 的全部业务字段（BS 不裁剪字段，否则限额与补贴规则失效）。
    /// 停用只置 Is_Del = 1，不删除记录；删除动作不提供，统一走停用。
    /// </summary>
    [RoutePrefix("api/card/account-types")]
    public class BsAccountTypesController : ApiController
    {
        private const string TypeSelect = @"
SELECT RTRIM(t.Type_No)     AS typeNo,
       t.Type_Name          AS typeName,
       ISNULL(t.Validity, 0) AS validity,
       ISNULL(t.Min_Balance, 0) AS minBalance,
       ISNULL(t.Subsidy, 0) AS subsidy,
       ISNULL(t.Max_IcFunds, 0) AS maxIcFunds,
       ISNULL(t.SF_Max_Fund, 0) AS sfMaxFund,
       ISNULL(t.SF_Max_DayFund, 0) AS sfMaxDayFund,
       ISNULL(t.SF_LimitTimes, 0) AS sfLimitTimes,
       ISNULL(t.SF_Max_Count, 0) AS sfMaxCount,
       ISNULL(t.SF_Discount, 100) AS sfDiscount,
       ISNULL(t.LH_Max_Fund, 0) AS lhMaxFund,
       ISNULL(t.LH_Max_DayFund, 0) AS lhMaxDayFund,
       ISNULL(t.LH_Discount, 100) AS lhDiscount,
       ISNULL(t.Small_Discount, 100) AS smallDiscount,
       ISNULL(t.Is_OnlySubsidy, 0) AS isOnlySubsidy,
       ISNULL(t.Is_Del, 0) AS isDel,
       t.Use_MOC            AS useMoc,
       t.Use_Repast         AS useRepast,
       t.Remark             AS remark,
       t.type_sign          AS typeSign,
       (SELECT COUNT(1) FROM dbo.ST_Card c WHERE RTRIM(c.Type_No) = RTRIM(t.Type_No)) AS cardCount
  FROM dbo.ST_CardType t";

        /// <summary>GET api/card/account-types：帐户类别列表，附下一个可用编号。</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("card:accountType:view")]
        public IHttpActionResult List(string keyword = null, bool includeDisabled = true)
        {
            using (var db = SqlAccess.Open())
            {
                var parameters = new List<SqlParameter>();
                var where = " WHERE 1 = 1";
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    where += " AND (t.Type_No LIKE @kw OR t.Type_Name LIKE @kw)";
                    parameters.Add(SqlSession.P("@kw", "%" + keyword.Trim() + "%"));
                }
                if (!includeDisabled) where += " AND ISNULL(t.Is_Del, 0) = 0";

                var items = db.Query<CardTypeRow>(TypeSelect + where + " ORDER BY t.Type_No", parameters.ToArray());
                return BsApi.Ok(new { total = items.Count, items, nextNo = NextTypeNo(db) });
            }
        }

        /// <summary>GET api/card/account-types/{typeNo}：帐户类别详情。</summary>
        [HttpGet]
        [Route("{typeNo}")]
        [BsRequire("card:accountType:view")]
        public IHttpActionResult Detail(string typeNo = null)
        {
            var no = CardBiz.NormalizeTypeNo(typeNo);
            using (var db = SqlAccess.Open())
            {
                var row = db.QuerySingle<CardTypeRow>(TypeSelect + " WHERE RTRIM(t.Type_No) = @no", SqlSession.P("@no", no));
                if (row == null) return BsApi.Fail(HttpStatusCode.NotFound, "40405", "帐户类别不存在");
                return BsApi.Ok(row);
            }
        }

        /// <summary>
        /// GET api/card/account-types/usage-options：使用范围候选数据。
        /// 终端机取 ST_MOC 中 System_No 为 LH / SF 的记录；餐别取 SF_Repast；
        /// 卡类型取 ST_CardInfo.Card_Type，用于决定“只能用补贴”是否可编辑。
        /// </summary>
        [HttpGet]
        [Route("usage-options")]
        [BsRequire("card:accountType:view")]
        public IHttpActionResult UsageOptions()
        {
            using (var db = SqlAccess.Open())
            {
                var cardInfo = db.QuerySingle<CardInfoTypeRow>(
                    "SELECT TOP 1 RTRIM(Card_Type) AS cardType FROM dbo.ST_CardInfo");
                var cardType = cardInfo == null ? string.Empty : (cardInfo.cardType ?? string.Empty);

                var machines = db.Query<MachineOptionRow>(@"
SELECT RTRIM(MOC_No) AS mocNo, MOC_Name AS mocName, RTRIM(System_No) AS systemNo
  FROM dbo.ST_MOC
 WHERE RTRIM(System_No) IN ('LH', 'SF')
 ORDER BY System_No, MOC_No");

                // SF_Repast 由消费子系统创建；未部署消费子系统时返回空列表，不影响帐户类别维护
                var hasRepast = db.ScalarInt(
                    "SELECT COUNT(1) FROM sys.objects WHERE object_id = OBJECT_ID('dbo.SF_Repast') AND type = 'U'") > 0;
                var repasts = hasRepast
                    ? db.Query<RepastOptionRow>(@"
SELECT RTRIM(Repast_No) AS repastNo, Repast_Name AS repastName,
       RTRIM(Bgn_Time) AS bgnTime, RTRIM(End_Time) AS endTime
  FROM dbo.SF_Repast
 ORDER BY Repast_No")
                    : new List<RepastOptionRow>();

                return BsApi.Ok(new
                {
                    cardType = cardType,
                    isIcCard = cardType.IndexOf("IC", StringComparison.OrdinalIgnoreCase) >= 0,
                    machines = machines,
                    repasts = repasts
                });
            }
        }

        /// <summary>POST api/card/account-types：新增帐户类别。押金、卡费与小账户上限属于全局卡务参数，不在此写入。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("card:accountType:create")]
        public IHttpActionResult Create([FromBody] CardTypeSaveRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var name = (request.TypeName ?? string.Empty).Trim();
            if (!CardRules.IsValidName(name))
                return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "帐户类别名称必填，长度 1 至 20 位");

            var fieldError = ValidateFields(request);
            if (fieldError != null) return fieldError;

            using (var db = SqlAccess.Open())
            {
                var typeNo = CardBiz.NormalizeTypeNo(request.TypeNo);
                if (typeNo.Length == 0) typeNo = NextTypeNo(db);
                if (typeNo.Length == 0)
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "帐户类别编号已用满 3 位，请手工录入字母编号");
                if (typeNo.Length > 3)
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "帐户类别编号为 1 至 3 位");

                if (db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_CardType WHERE RTRIM(Type_No) = @no", SqlSession.P("@no", typeNo)) > 0)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40907", "帐户类别编号已存在");
                if (db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_CardType WHERE Type_Name = @name", SqlSession.P("@name", name)) > 0)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40906", "帐户类别名称已存在");

                db.Begin();
                try
                {
                    db.Exec(@"
INSERT INTO dbo.ST_CardType
    (Type_No, Type_Name, Min_Balance, Subsidy, Validity, Use_MOC,
     SF_Max_Fund, SF_Max_DayFund, SF_LimitTimes, Max_IcFunds, SF_Max_Count, SF_Discount,
     LH_Max_Fund, LH_Max_DayFund, LH_Discount, Use_Repast, Small_Discount,
     Is_Del, Is_OnlySubsidy, Remark, type_sign)
VALUES
    (@no, @name, @minBalance, @subsidy, @validity, @useMoc,
     @sfMaxFund, @sfMaxDayFund, @sfLimitTimes, @maxIcFunds, @sfMaxCount, @sfDiscount,
     @lhMaxFund, @lhMaxDayFund, @lhDiscount, @useRepast, @smallDiscount,
     0, @onlySubsidy, @remark, @typeSign)",
                        SqlSession.P("@no", typeNo),
                        SqlSession.P("@name", name),
                        SqlSession.P("@minBalance", request.MinBalance ?? 0m),
                        SqlSession.P("@subsidy", request.Subsidy ?? 0m),
                        SqlSession.P("@validity", request.Validity ?? 365),
                        SqlSession.P("@useMoc", CardBiz.Cut(request.UseMoc, 3000)),
                        SqlSession.P("@sfMaxFund", request.SfMaxFund ?? 0m),
                        SqlSession.P("@sfMaxDayFund", request.SfMaxDayFund ?? 0m),
                        SqlSession.P("@sfLimitTimes", request.SfLimitTimes ?? 0),
                        SqlSession.P("@maxIcFunds", request.MaxIcFunds ?? 0m),
                        SqlSession.P("@sfMaxCount", request.SfMaxCount ?? 0),
                        SqlSession.P("@sfDiscount", request.SfDiscount ?? 100),
                        SqlSession.P("@lhMaxFund", request.LhMaxFund ?? 0m),
                        SqlSession.P("@lhMaxDayFund", request.LhMaxDayFund ?? 0m),
                        SqlSession.P("@lhDiscount", request.LhDiscount ?? 100),
                        SqlSession.P("@useRepast", CardBiz.Cut(request.UseRepast, 3000)),
                        SqlSession.P("@smallDiscount", request.SmallDiscount ?? 100),
                        SqlSession.P("@onlySubsidy", request.IsOnlySubsidy),
                        SqlSession.P("@remark", CardBiz.Cut(request.Remark, 50)),
                        SqlSession.P("@typeSign", CardBiz.Cut(request.TypeSign, 20)));

                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    BsAudit.Log("card-account-type", "create", "cardType", typeNo, null, request, false, ex.Message);
                    return BsApi.ServerError("新增帐户类别失败：" + ex.Message);
                }

                var created = db.QuerySingle<CardTypeRow>(TypeSelect + " WHERE RTRIM(t.Type_No) = @no", SqlSession.P("@no", typeNo));
                BsAudit.Log("card-account-type", "create", "cardType", typeNo, null, created);
                return BsApi.Ok(created, "帐户类别已新增");
            }
        }

        /// <summary>PUT api/card/account-types/{typeNo}：修改帐户类别，编号不可改。</summary>
        [HttpPut]
        [Route("{typeNo}")]
        [BsRequire("card:accountType:update")]
        public IHttpActionResult Update(string typeNo, [FromBody] CardTypeSaveRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var no = CardBiz.NormalizeTypeNo(typeNo);
            var name = (request.TypeName ?? string.Empty).Trim();
            if (!CardRules.IsValidName(name))
                return BsApi.Fail(HttpStatusCode.BadRequest, "40005", "帐户类别名称必填，长度 1 至 20 位");

            var fieldError = ValidateFields(request);
            if (fieldError != null) return fieldError;

            using (var db = SqlAccess.Open())
            {
                var before = db.QuerySingle<CardTypeRow>(TypeSelect + " WHERE RTRIM(t.Type_No) = @no", SqlSession.P("@no", no));
                if (before == null) return BsApi.Fail(HttpStatusCode.NotFound, "40405", "帐户类别不存在");
                if (db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_CardType WHERE Type_Name = @name AND RTRIM(Type_No) <> @no",
                        SqlSession.P("@name", name), SqlSession.P("@no", no)) > 0)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40906", "帐户类别名称已存在");

                db.Begin();
                try
                {
                    db.Exec(@"
UPDATE dbo.ST_CardType
   SET Type_Name = @name, Min_Balance = @minBalance, Subsidy = @subsidy, Validity = @validity,
       Use_MOC = @useMoc, SF_Max_Fund = @sfMaxFund, SF_Max_DayFund = @sfMaxDayFund,
       SF_LimitTimes = @sfLimitTimes, Max_IcFunds = @maxIcFunds, SF_Max_Count = @sfMaxCount,
       SF_Discount = @sfDiscount, LH_Max_Fund = @lhMaxFund, LH_Max_DayFund = @lhMaxDayFund,
       LH_Discount = @lhDiscount, Use_Repast = @useRepast, Small_Discount = @smallDiscount,
       Is_OnlySubsidy = @onlySubsidy, Remark = @remark, type_sign = @typeSign
 WHERE RTRIM(Type_No) = @no",
                        SqlSession.P("@no", no),
                        SqlSession.P("@name", name),
                        SqlSession.P("@minBalance", request.MinBalance ?? 0m),
                        SqlSession.P("@subsidy", request.Subsidy ?? 0m),
                        SqlSession.P("@validity", request.Validity ?? 365),
                        SqlSession.P("@useMoc", CardBiz.Cut(request.UseMoc, 3000)),
                        SqlSession.P("@sfMaxFund", request.SfMaxFund ?? 0m),
                        SqlSession.P("@sfMaxDayFund", request.SfMaxDayFund ?? 0m),
                        SqlSession.P("@sfLimitTimes", request.SfLimitTimes ?? 0),
                        SqlSession.P("@maxIcFunds", request.MaxIcFunds ?? 0m),
                        SqlSession.P("@sfMaxCount", request.SfMaxCount ?? 0),
                        SqlSession.P("@sfDiscount", request.SfDiscount ?? 100),
                        SqlSession.P("@lhMaxFund", request.LhMaxFund ?? 0m),
                        SqlSession.P("@lhMaxDayFund", request.LhMaxDayFund ?? 0m),
                        SqlSession.P("@lhDiscount", request.LhDiscount ?? 100),
                        SqlSession.P("@useRepast", CardBiz.Cut(request.UseRepast, 3000)),
                        SqlSession.P("@smallDiscount", request.SmallDiscount ?? 100),
                        SqlSession.P("@onlySubsidy", request.IsOnlySubsidy),
                        SqlSession.P("@remark", CardBiz.Cut(request.Remark, 50)),
                        SqlSession.P("@typeSign", CardBiz.Cut(request.TypeSign, 20)));
                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    BsAudit.Log("card-account-type", "update", "cardType", no, before, request, false, ex.Message);
                    return BsApi.ServerError("修改帐户类别失败：" + ex.Message);
                }

                var after = db.QuerySingle<CardTypeRow>(TypeSelect + " WHERE RTRIM(t.Type_No) = @no", SqlSession.P("@no", no));
                BsAudit.Log("card-account-type", "update", "cardType", no, before, after);
                return BsApi.Ok(after, "帐户类别已保存，新限额立即对新旧卡生效");
            }
        }

        /// <summary>PUT api/card/account-types/{typeNo}/status：停用或启用（删除不提供）。</summary>
        [HttpPut]
        [Route("{typeNo}/status")]
        [BsRequire("card:accountType:delete")]
        public IHttpActionResult SetStatus(string typeNo, [FromBody] CardTypeStatusRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var no = CardBiz.NormalizeTypeNo(typeNo);
            using (var db = SqlAccess.Open())
            {
                var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_CardType WHERE RTRIM(Type_No) = @no", SqlSession.P("@no", no));
                if (exists == 0) return BsApi.Fail(HttpStatusCode.NotFound, "40405", "帐户类别不存在");

                if (request.Disabled)
                {
                    var occupied = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_Card WHERE RTRIM(Type_No) = @no", SqlSession.P("@no", no));
                    if (occupied > 0)
                        return BsApi.Fail(HttpStatusCode.Conflict, "40908", string.Format("该帐户类别下仍有 {0} 个未销户账户，请先处理后再停用", occupied));
                }

                var affected = db.Exec("UPDATE dbo.ST_CardType SET Is_Del = @del WHERE RTRIM(Type_No) = @no",
                    SqlSession.P("@del", request.Disabled), SqlSession.P("@no", no));
                if (affected == 0) return BsApi.Fail(HttpStatusCode.NotFound, "40405", "帐户类别不存在");

                BsAudit.Log("card-account-type", request.Disabled ? "disable" : "enable", "cardType", no,
                    new { isDel = !request.Disabled }, new { isDel = request.Disabled });
                return BsApi.Ok(new { typeNo = no, isDel = request.Disabled }, request.Disabled ? "帐户类别已停用" : "帐户类别已启用");
            }
        }

        /// <summary>帐户类别编号生成：取现有纯数字编号最大值加一，保留原位数，超过 3 位时提示手工录入。</summary>
        private static string NextTypeNo(SqlSession db)
        {
            var rows = db.Query<CardTypeNoRow>(@"
SELECT RTRIM(Type_No) AS typeNo FROM dbo.ST_CardType
 WHERE RTRIM(Type_No) NOT LIKE '%[^0-9]%' AND LEN(RTRIM(Type_No)) BETWEEN 1 AND 3");
            var max = 0;
            var width = 2;
            foreach (var row in rows)
            {
                var text = (row.typeNo ?? string.Empty).Trim();
                if (text.Length == 0) continue;
                int value;
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > max)
                {
                    max = value;
                    width = text.Length;
                }
            }
            var next = max + 1;
            if (next > 999) return string.Empty;
            var result = next.ToString(CultureInfo.InvariantCulture);
            return result.Length >= width ? result : result.PadLeft(width, '0');
        }

        private IHttpActionResult ValidateFields(CardTypeSaveRequest request)
        {
            if (request.Validity.HasValue && (request.Validity.Value < 1 || request.Validity.Value > 3650))
                return BsApi.Fail(HttpStatusCode.BadRequest, "40009", "有效期天数必须在 1 至 3650 之间");

            var moneyFields = new[]
            {
                new object[] { "最低余额", request.MinBalance },
                new object[] { "补贴标准", request.Subsidy },
                new object[] { "IC 离线限额", request.MaxIcFunds },
                new object[] { "售饭单次上限", request.SfMaxFund },
                new object[] { "售饭日上限", request.SfMaxDayFund },
                new object[] { "计次上限", request.SfMaxCount },
                new object[] { "灵活消费单次上限", request.LhMaxFund },
                new object[] { "灵活消费日上限", request.LhMaxDayFund },
            };
            foreach (var item in moneyFields)
            {
                string error;
                if (!CardBiz.IsValidMoney(item[1] as decimal?, true, out error))
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40009", item[0] + error);
            }

            var percentFields = new[]
            {
                new object[] { "售饭次数", request.SfLimitTimes },
                new object[] { "售饭折扣", request.SfDiscount },
                new object[] { "灵活消费折扣", request.LhDiscount },
                new object[] { "小账户折扣", request.SmallDiscount },
            };
            foreach (var item in percentFields)
            {
                var value = item[1] as int?;
                if (value.HasValue && (value.Value < 0 || value.Value > 100))
                    return BsApi.Fail(HttpStatusCode.BadRequest, "40009", item[0] + "必须在 0 至 100 之间");
            }
            return null;
        }
    }

    public class CardTypeRow
    {
        public string typeNo { get; set; }
        public string typeName { get; set; }
        public int? validity { get; set; }
        public decimal? minBalance { get; set; }
        public decimal? subsidy { get; set; }
        public decimal? maxIcFunds { get; set; }
        public decimal? sfMaxFund { get; set; }
        public decimal? sfMaxDayFund { get; set; }
        public int? sfLimitTimes { get; set; }
        public int? sfMaxCount { get; set; }
        public int? sfDiscount { get; set; }
        public decimal? lhMaxFund { get; set; }
        public decimal? lhMaxDayFund { get; set; }
        public int? lhDiscount { get; set; }
        public int? smallDiscount { get; set; }
        public bool? isOnlySubsidy { get; set; }
        public bool? isDel { get; set; }
        // 以下三项来自 ST_CardInfo 全局单记录（open-options 里 OUTER APPLY 取），
        // 显式声明属性才能让 Dapper 映射出来；否则 SQL 里 SELECT 了也会被丢弃，前端拿不到值
        public decimal? foregift { get; set; }
        public decimal? charge { get; set; }
        public decimal? smallAccountMax { get; set; }
        public string useMoc { get; set; }
        public string useRepast { get; set; }
        public string remark { get; set; }
        public string typeSign { get; set; }
        public int cardCount { get; set; }
    }

    public class CardTypeNoRow
    {
        public string typeNo { get; set; }
    }

    public class CardTypeSaveRequest
    {
        public string TypeNo { get; set; }
        public string TypeName { get; set; }
        public int? Validity { get; set; }
        public decimal? MinBalance { get; set; }
        public decimal? Subsidy { get; set; }
        public decimal? MaxIcFunds { get; set; }
        public decimal? SfMaxFund { get; set; }
        public decimal? SfMaxDayFund { get; set; }
        public int? SfLimitTimes { get; set; }
        public int? SfMaxCount { get; set; }
        public int? SfDiscount { get; set; }
        public decimal? LhMaxFund { get; set; }
        public decimal? LhMaxDayFund { get; set; }
        public int? LhDiscount { get; set; }
        public int? SmallDiscount { get; set; }
        public bool IsOnlySubsidy { get; set; }
        public string UseMoc { get; set; }
        public string UseRepast { get; set; }
        public string Remark { get; set; }
        public string TypeSign { get; set; }
    }

    public class CardTypeStatusRequest
    {
        public bool Disabled { get; set; }
    }

    /// <summary>使用范围候选：当前全局卡类型。</summary>
    public class CardInfoTypeRow
    {
        public string cardType { get; set; }
    }

    /// <summary>使用范围候选：LH / SF 终端机。</summary>
    public class MachineOptionRow
    {
        public string mocNo { get; set; }
        public string mocName { get; set; }
        public string systemNo { get; set; }
    }

    /// <summary>使用范围候选：餐别。</summary>
    public class RepastOptionRow
    {
        public string repastNo { get; set; }
        public string repastName { get; set; }
        public string bgnTime { get; set; }
        public string endTime { get; set; }
    }
}
