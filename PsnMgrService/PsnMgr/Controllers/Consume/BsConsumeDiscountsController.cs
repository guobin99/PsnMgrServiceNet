using PsnMgr.Bs;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net;
using System.Web.Http;
using System;

namespace PsnMgr.Controllers.Consume
{
    /// <summary>
    /// 打折类型设置：LH_DiscountKind 主表 + 五张区间子表。
    /// Discount_Option 是选项位（与 CS 的 chkDiscount 复选框一一对应）：
    ///   1 客户类别打折、2 时段打折、4 时长打折、8 节假日打折、16 星期打折、32 分钟折算。
    /// 区间保存为“全量替换 + 整体校验”，比 CS 的逐条校验更严格但结果一致。
    /// </summary>
    [RoutePrefix("api/consume/discounts")]
    public class BsConsumeDiscountsController : BsConsumeControllerBase
    {

        private static string CurrentUser { get { return BsIdentity.CurrentUserNo(); } }
        private static string ClientIp
        {
            get
            {
                var context = System.Web.HttpContext.Current;
                return context == null || context.Request == null ? null : context.Request.UserHostAddress;
            }
        }

        private const int BitTimePart = 2;
        private const int BitTimeLen = 4;
        private const int BitFeast = 8;
        private const int BitWeek = 16;
        private const int BitMinute = 32;

        /// <summary>GET api/consume/discounts：方案列表，含规则摘要与引用终端数。</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("consume:discount:view")]
        public IHttpActionResult List(string keyword = null, bool? enabled = null,
            int page = 1, int pageSize = 100)
        {
            page = ConsumeRules.ClampPage(page);
            pageSize = ConsumeRules.ClampPageSize(pageSize, 100);

            var db = OpenDb();
            var where = " WHERE 1 = 1";
            var parameters = new List<SqlParameter>();
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                where += " AND (d.Discount_Name LIKE @key OR CAST(d.Discount_Kind AS VARCHAR(10)) LIKE @key)";
                parameters.Add(SqlSession.P("@key", "%" + ConsumeRules.Trim(keyword) + "%"));
            }
            if (enabled.HasValue)
            {
                where += " AND ISNULL(d.BS_Is_Enable, 1) = @enabled";
                parameters.Add(SqlSession.P("@enabled", enabled.Value ? 1 : 0));
            }

            var items = db.Query<ConsumeDiscountRow>(@"
    SELECT d.Discount_Kind AS kind, d.Discount_Name AS name, d.Default_ConsumeFund AS defaultFund,
           ISNULL(d.Alarm_OverTime, 0) AS alarmOverTime, ISNULL(d.Discount_Option, 0) AS [option],
           ISNULL(d.Is_LeastConsume, 0) AS isLeastConsume, ISNULL(d.LeastConsume_Fund, 0) AS leastFund,
           d.Remark AS remark, ISNULL(d.BS_Is_Enable, 1) AS enabled,
           (SELECT COUNT(1) FROM dbo.LH_TimePartDiscount r WHERE r.Discount_Kind = d.Discount_Kind) AS timePartCount,
           (SELECT COUNT(1) FROM dbo.LH_MinuteDiscount r WHERE r.Discount_Kind = d.Discount_Kind) AS minuteCount,
           (SELECT COUNT(1) FROM dbo.LH_TimeLenDiscount r WHERE r.Discount_Kind = d.Discount_Kind) AS timeLenCount,
           (SELECT COUNT(1) FROM dbo.LH_FeastDiscount r WHERE r.Discount_Kind = d.Discount_Kind) AS feastCount,
           (SELECT COUNT(1) FROM dbo.LH_WeekDiscount r WHERE r.Discount_Kind = d.Discount_Kind) AS weekCount,
           (SELECT COUNT(1) FROM dbo.ST_MOC m WHERE m.Discount_Kind = d.Discount_Kind) AS mocCount
      FROM dbo.LH_DiscountKind d" + where + @"
     ORDER BY d.Discount_Kind", parameters.ToArray());

            foreach (var item in items) FillDerived(item);

            return BsApi.Ok(new
            {
                total = items.Count,
                items = items.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
                optionBits = OptionBits(),
            });
        }

        /// <summary>GET api/consume/discounts/{kind}：方案详情，含五类区间。</summary>
        [HttpGet]
        [Route("{kind}")]
        [BsRequire("consume:discount:view")]
        public IHttpActionResult Detail(int kind)
        {
            var db = OpenDb();
            var row = db.QuerySingle<ConsumeDiscountRow>(@"
    SELECT d.Discount_Kind AS kind, d.Discount_Name AS name, d.Default_ConsumeFund AS defaultFund,
           ISNULL(d.Alarm_OverTime, 0) AS alarmOverTime, ISNULL(d.Discount_Option, 0) AS [option],
           ISNULL(d.Is_LeastConsume, 0) AS isLeastConsume, ISNULL(d.LeastConsume_Fund, 0) AS leastFund,
           d.Remark AS remark, ISNULL(d.BS_Is_Enable, 1) AS enabled,
           (SELECT COUNT(1) FROM dbo.ST_MOC m WHERE m.Discount_Kind = d.Discount_Kind) AS mocCount
      FROM dbo.LH_DiscountKind d WHERE d.Discount_Kind = @kind", SqlSession.P("@kind", kind));
            if (row == null) return BsApi.Fail((HttpStatusCode)404, "40404", "打折方案不存在，可能已被他人删除");

            FillDerived(row);

            return BsApi.Ok(new
            {
                row.kind,
                row.name,
                row.defaultFund,
                row.alarmOverTime,
                row.option,
                row.isLeastConsume,
                row.leastFund,
                row.remark,
                row.enabled,
                row.mocCount,
                row.optionText,
                timePart = db.Query<ConsumeRangeRow>(@"
    SELECT ID_KEY AS idKey, Bgn_Time AS bgn, End_Time AS [end], Discount_Num AS discountNum, Remark AS remark
      FROM dbo.LH_TimePartDiscount WHERE Discount_Kind = @kind ORDER BY Bgn_Time, ID_KEY", SqlSession.P("@kind", kind)),
                minute = db.Query<ConsumeRangeRow>(@"
    SELECT ID_KEY AS idKey, Bgn_Minute AS bgnValue, End_Minute AS endValue, Discount_Minute AS extra, Remark AS remark
      FROM dbo.LH_MinuteDiscount WHERE Discount_Kind = @kind ORDER BY Bgn_Minute, ID_KEY", SqlSession.P("@kind", kind)),
                timeLen = db.Query<ConsumeRangeRow>(@"
    SELECT ID_KEY AS idKey, Bgn_TimeLen AS bgnFloat, End_TimeLen AS endFloat, Discount_Num AS discountNum, Remark AS remark
      FROM dbo.LH_TimeLenDiscount WHERE Discount_Kind = @kind ORDER BY Bgn_TimeLen, ID_KEY", SqlSession.P("@kind", kind)),
                feast = db.Query<ConsumeRangeRow>(@"
    SELECT ID_KEY AS idKey, Feast_Date AS [date], Discount_Num AS discountNum, Remark AS remark
      FROM dbo.LH_FeastDiscount WHERE Discount_Kind = @kind ORDER BY Feast_Date, ID_KEY", SqlSession.P("@kind", kind)),
                week = db.Query<ConsumeRangeRow>(@"
    SELECT ID_KEY AS idKey, Week_No AS weekNo, Discount_Num AS discountNum, Remark AS remark
      FROM dbo.LH_WeekDiscount WHERE Discount_Kind = @kind ORDER BY Week_No, ID_KEY", SqlSession.P("@kind", kind)),
                optionBits = OptionBits(),
            });
        }

        /// <summary>POST api/consume/discounts：新增方案（编号为自增列，由库生成）。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("consume:discount:create")]
        public IHttpActionResult Create(ConsumeDiscountRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var error = ValidateKind(null, request, null, out var option);
            if (error != null) return error;

            var db = OpenDb();
            error = ValidateKind(db, request, null, out option);
            if (error != null) return error;

            db.Begin();
            try
            {
                db.Exec(@"INSERT INTO dbo.LH_DiscountKind (Discount_Name, Default_ConsumeFund, Alarm_OverTime, Discount_Option,
                                                    Is_LeastConsume, LeastConsume_Fund, Remark, BS_Is_Enable)
    VALUES (@name, @fund, @alarm, @option, @least, @leastFund, @remark, @enabled)",
                    SqlSession.P("@name", ConsumeRules.Cut(request.Name, 30)),
                    SqlSession.P("@fund", request.DefaultFund ?? 0m),
                    SqlSession.P("@alarm", request.AlarmOverTime ?? 0),
                    SqlSession.P("@option", option),
                    SqlSession.P("@least", request.IsLeastConsume ? 1 : 0),
                    SqlSession.P("@leastFund", request.LeastFund ?? 0m),
                    SqlSession.P("@remark", ConsumeRules.Cut(request.Remark, 20)),
                    SqlSession.P("@enabled", request.Enabled == false ? 0 : 1));

                var kind = db.ScalarInt("SELECT MAX(Discount_Kind) FROM dbo.LH_DiscountKind");
                ConsumeLog.Write(db, "LH_DiscountKind", kind.ToString(CultureInfo.InvariantCulture), "CREATE", null, null,
                    $"新增打折方案 {kind} {request.Name}，选项位 {option}", CurrentUser, ClientIp);
                db.Commit();

                BsAudit.Log("consume-discount", "create", "discount", kind.ToString(CultureInfo.InvariantCulture), null, request);
                return BsApi.Ok(new { kind, option, optionText = OptionText(option) });
            }
            catch
            {
                db.Rollback();
                throw;
            }
        }

        /// <summary>PUT api/consume/discounts/{kind}：修改基本信息与选项位。</summary>
        [HttpPut]
        [Route("{kind}")]
        [BsRequire("consume:discount:update")]
        public IHttpActionResult Update(int kind, ConsumeDiscountRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");

            var db = OpenDb();
            var current = db.QuerySingle<ConsumeDiscountRow>(
                "SELECT Discount_Kind AS kind, Discount_Name AS name, ISNULL(Discount_Option, 0) AS [option] FROM dbo.LH_DiscountKind WHERE Discount_Kind = @kind",
                SqlSession.P("@kind", kind));
            if (current == null) return BsApi.Fail((HttpStatusCode)404, "40404", "打折方案不存在，可能已被他人删除");

            var error = ValidateKind(db, request, kind, out var option);
            if (error != null) return error;

            // 取消勾选某一类规则时，对应区间会被删除，这里先算清条数供页面确认
            var removed = new Dictionary<string, int>
            {
                ["timePart"] = (current.option & BitTimePart) != 0 && (option & BitTimePart) == 0 ? CountRanges(db, kind, "timepart") : 0,
                ["timeLen"] = (current.option & BitTimeLen) != 0 && (option & BitTimeLen) == 0 ? CountRanges(db, kind, "timelen") : 0,
                ["feast"] = (current.option & BitFeast) != 0 && (option & BitFeast) == 0 ? CountRanges(db, kind, "feast") : 0,
                ["week"] = (current.option & BitWeek) != 0 && (option & BitWeek) == 0 ? CountRanges(db, kind, "week") : 0,
                ["minute"] = (current.option & BitMinute) != 0 && (option & BitMinute) == 0 ? CountRanges(db, kind, "minute") : 0,
            };
            var removedTotal = removed.Values.Sum();
            if (removedTotal > 0 && !request.ConfirmRemoveRanges)
                return BsApi.Fail((HttpStatusCode)409, "40406",
                    $"取消勾选将删除该类已有的 {removedTotal} 条区间记录（" +
                    string.Join("、", removed.Where(pair => pair.Value > 0).Select(pair => RangeLabel(pair.Key) + " " + pair.Value + " 条")) +
                    "），确认继续请再次提交");

            db.Begin();
            try
            {
                db.Exec(@"UPDATE dbo.LH_DiscountKind
       SET Discount_Name = @name, Default_ConsumeFund = @fund, Alarm_OverTime = @alarm,
           Discount_Option = @option, Is_LeastConsume = @least, LeastConsume_Fund = @leastFund, Remark = @remark
     WHERE Discount_Kind = @kind",
                    SqlSession.P("@name", ConsumeRules.Cut(request.Name, 30)),
                    SqlSession.P("@fund", request.DefaultFund ?? 0m),
                    SqlSession.P("@alarm", request.AlarmOverTime ?? 0),
                    SqlSession.P("@option", option),
                    SqlSession.P("@least", request.IsLeastConsume ? 1 : 0),
                    SqlSession.P("@leastFund", request.LeastFund ?? 0m),
                    SqlSession.P("@remark", ConsumeRules.Cut(request.Remark, 20)),
                    SqlSession.P("@kind", kind));

                // 未勾选的选项必须清空区间，否则会残留“未启用的区间”
                foreach (var pair in removed.Where(pair => pair.Value > 0))
                {
                    db.Exec("DELETE FROM dbo." + SubTable(pair.Key) + " WHERE Discount_Kind = @kind", SqlSession.P("@kind", kind));
                }

                if (!string.Equals(current.name, ConsumeRules.Cut(request.Name, 30), StringComparison.Ordinal))
                    ConsumeLog.Write(db, "LH_DiscountKind", kind.ToString(CultureInfo.InvariantCulture), "UPDATE", "Discount_Name",
                        current.name, request.Name, CurrentUser, ClientIp);
                if (current.option != option)
                    ConsumeLog.Write(db, "LH_DiscountKind", kind.ToString(CultureInfo.InvariantCulture), "UPDATE", "Discount_Option",
                        current.option.ToString(CultureInfo.InvariantCulture), option.ToString(CultureInfo.InvariantCulture),
                        CurrentUser, ClientIp, OptionText(option));
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-discount", "update", "discount", kind.ToString(CultureInfo.InvariantCulture), current, request);
            return BsApi.Ok(new { kind, option, optionText = OptionText(option), removedRanges = removedTotal });
        }

        /// <summary>PUT api/consume/discounts/{kind}/ranges/{type}：全量替换某类区间。</summary>
        [HttpPut]
        [Route("{kind}/ranges/{type}")]
        [BsRequire("consume:discount:update")]
        public IHttpActionResult ReplaceRanges(int kind, string type, ConsumeRangeReplaceRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var key = ConsumeRules.Trim(type).ToLowerInvariant();
            if (!RangeTypes.Contains(key)) return BsApi.BadRequest("区间类型只能是 timepart、minute、timelen、feast 或 week");

            var db = OpenDb();
            var current = db.QuerySingle<ConsumeDiscountRow>(
                "SELECT Discount_Kind AS kind, ISNULL(Discount_Option, 0) AS [option] FROM dbo.LH_DiscountKind WHERE Discount_Kind = @kind",
                SqlSession.P("@kind", kind));
            if (current == null) return BsApi.Fail((HttpStatusCode)404, "40404", "打折方案不存在，可能已被他人删除");

            var bit = RangeBit(key);
            if (bit > 0 && (current.option & bit) == 0)
                return BsApi.Fail((HttpStatusCode)409, "40406", $"未勾选“{RangeLabel(key)}”选项，不能维护该类区间；请先在方案基本信息中勾选");

            var items = request.Items ?? new List<ConsumeRangeRow>();
            var error = ValidateRanges(key, items);
            if (error != null) return error;

            var beforeCount = CountRanges(db, kind, key);

            db.Begin();
            try
            {
                db.Exec("DELETE FROM dbo." + SubTable(key) + " WHERE Discount_Kind = @kind", SqlSession.P("@kind", kind));
                switch (key)
                {
                    case "timepart":
                        foreach (var item in items)
                        {
                            db.Exec(@"INSERT INTO dbo.LH_TimePartDiscount (Discount_Kind, Bgn_Time, End_Time, Discount_Num, Remark)
    VALUES (@kind, @bgn, @end, @num, @remark)",
                                SqlSession.P("@kind", kind),
                                SqlSession.P("@bgn", ConsumeRules.NormTime(item.bgn)),
                                SqlSession.P("@end", ConsumeRules.NormTime(item.end)),
                                SqlSession.P("@num", item.discountNum ?? 0),
                                SqlSession.P("@remark", ConsumeRules.Cut(item.remark, 20)));
                        }
                        break;
                    case "minute":
                        foreach (var item in items)
                        {
                            db.Exec(@"INSERT INTO dbo.LH_MinuteDiscount (Discount_Kind, Bgn_Minute, End_Minute, Discount_Minute, Remark)
    VALUES (@kind, @bgn, @end, @extra, @remark)",
                                SqlSession.P("@kind", kind),
                                SqlSession.P("@bgn", item.bgnValue ?? 0),
                                SqlSession.P("@end", item.endValue ?? 0),
                                SqlSession.P("@extra", item.extra ?? 0),
                                SqlSession.P("@remark", ConsumeRules.Cut(item.remark, 20)));
                        }
                        break;
                    case "timelen":
                        foreach (var item in items)
                        {
                            db.Exec(@"INSERT INTO dbo.LH_TimeLenDiscount (Discount_Kind, Bgn_TimeLen, End_TimeLen, Discount_Num, Remark)
    VALUES (@kind, @bgn, @end, @num, @remark)",
                                SqlSession.P("@kind", kind),
                                SqlSession.P("@bgn", item.bgnFloat ?? 0m),
                                SqlSession.P("@end", item.endFloat ?? 0m),
                                SqlSession.P("@num", item.discountNum ?? 0),
                                SqlSession.P("@remark", ConsumeRules.Cut(item.remark, 20)));
                        }
                        break;
                    case "feast":
                        foreach (var item in items)
                        {
                            db.Exec(@"INSERT INTO dbo.LH_FeastDiscount (Discount_Kind, Feast_Date, Discount_Num, Remark)
    VALUES (@kind, @date, @num, @remark)",
                                SqlSession.P("@kind", kind),
                                SqlSession.P("@date", ConsumeRules.Trim(item.date)),
                                SqlSession.P("@num", item.discountNum ?? 0),
                                SqlSession.P("@remark", ConsumeRules.Cut(item.remark, 20)));
                        }
                        break;
                    default:
                        foreach (var item in items)
                        {
                            db.Exec(@"INSERT INTO dbo.LH_WeekDiscount (Discount_Kind, Week_No, Discount_Num, Remark)
    VALUES (@kind, @week, @num, @remark)",
                                SqlSession.P("@kind", kind),
                                SqlSession.P("@week", item.weekNo ?? 0),
                                SqlSession.P("@num", item.discountNum ?? 0),
                                SqlSession.P("@remark", ConsumeRules.Cut(item.remark, 20)));
                        }
                        break;
                }

                ConsumeLog.Write(db, SubTable(key), kind.ToString(CultureInfo.InvariantCulture), "UPDATE", null,
                    beforeCount.ToString(CultureInfo.InvariantCulture), items.Count.ToString(CultureInfo.InvariantCulture),
                    CurrentUser, ClientIp, $"全量替换{RangeLabel(key)}区间：{items.Count} 条");
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-discount", "replace-ranges", "discount", kind.ToString(CultureInfo.InvariantCulture) + "/" + key, null, new { count = items.Count });
            return BsApi.Ok(new { kind, type = key, count = items.Count });
        }

        /// <summary>PATCH api/consume/discounts/{kind}/status：启停方案。</summary>
        [HttpPatch]
        [Route("{kind}/status")]
        [BsRequire("consume:discount:update")]
        public IHttpActionResult SetStatus(int kind, ConsumeStatusRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var db = OpenDb();
            var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.LH_DiscountKind WHERE Discount_Kind = @kind", SqlSession.P("@kind", kind)) > 0;
            if (!exists) return BsApi.Fail((HttpStatusCode)404, "40404", "打折方案不存在，可能已被他人删除");

            db.Begin();
            try
            {
                db.Exec("UPDATE dbo.LH_DiscountKind SET BS_Is_Enable = @enabled WHERE Discount_Kind = @kind",
                    SqlSession.P("@enabled", request.Enabled ? 1 : 0), SqlSession.P("@kind", kind));
                ConsumeLog.Write(db, "LH_DiscountKind", kind.ToString(CultureInfo.InvariantCulture), "STATUS", "BS_Is_Enable",
                    request.Enabled ? "0" : "1", request.Enabled ? "1" : "0", CurrentUser, ClientIp, request.Reason);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-discount", request.Enabled ? "enable" : "disable", "discount", kind.ToString(CultureInfo.InvariantCulture), null, null);
            return BsApi.Ok(new { kind, enabled = request.Enabled });
        }

        /// <summary>GET api/consume/discounts/{kind}/references：引用终端清单。</summary>
        [HttpGet]
        [Route("{kind}/references")]
        [BsRequire("consume:discount:view")]
        public IHttpActionResult References(int kind)
        {
            var db = OpenDb();
            var mocs = db.Query<ConsumeCodeRow>(
                "SELECT MOC_No AS code, MOC_Name AS name FROM dbo.ST_MOC WHERE Discount_Kind = @kind ORDER BY MOC_No",
                SqlSession.P("@kind", kind)).Select(row => (row.code ?? string.Empty) + " " + (row.name ?? string.Empty)).ToList();

            return BsApi.Ok(new
            {
                kind,
                deletable = mocs.Count == 0,
                mocCount = mocs.Count,
                mocs,
                message = mocs.Count == 0 ? null : $"该方案被 {mocs.Count} 台终端引用：{string.Join("、", mocs.Take(10))}",
            });
        }

        /// <summary>DELETE api/consume/discounts/{kind}：删除方案（含五类区间），被终端引用时拒绝。</summary>
        [HttpDelete]
        [Route("{kind}")]
        [BsRequire("consume:discount:delete")]
        public IHttpActionResult Delete(int kind)
        {
            var db = OpenDb();
            db.Begin();
            try
            {
                var current = db.QuerySingle<ConsumeDiscountRow>(
                    "SELECT Discount_Kind AS kind, Discount_Name AS name FROM dbo.LH_DiscountKind WITH (UPDLOCK) WHERE Discount_Kind = @kind",
                    SqlSession.P("@kind", kind));
                if (current == null)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)404, "40404", "打折方案不存在，可能已被他人删除");
                }

                var refs = ConsumeRef.DiscountRefs(db, kind);
                if (refs.Count > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)409, "40403", $"该方案被 {string.Join("、", refs)} 引用，不能删除；请先在终端机设置中解除引用");
                }

                foreach (var key in RangeTypes)
                    db.Exec("DELETE FROM dbo." + SubTable(key) + " WHERE Discount_Kind = @kind", SqlSession.P("@kind", kind));
                db.Exec("DELETE FROM dbo.LH_DiscountKind WHERE Discount_Kind = @kind", SqlSession.P("@kind", kind));

                ConsumeLog.Write(db, "LH_DiscountKind", kind.ToString(CultureInfo.InvariantCulture), "DELETE", null,
                    current.name, null, CurrentUser, ClientIp, "同时删除五类区间");
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-discount", "delete", "discount", kind.ToString(CultureInfo.InvariantCulture), null, null);
            return BsApi.Ok(new { kind });
        }

        private static readonly string[] RangeTypes = { "timepart", "minute", "timelen", "feast", "week" };

        private static string SubTable(string type)
        {
            switch (type)
            {
                case "timepart": return "LH_TimePartDiscount";
                case "minute": return "LH_MinuteDiscount";
                case "timelen": return "LH_TimeLenDiscount";
                case "feast": return "LH_FeastDiscount";
                default: return "LH_WeekDiscount";
            }
        }

        private static int RangeBit(string type)
        {
            switch (type)
            {
                case "timepart": return BitTimePart;
                case "minute": return BitMinute;
                case "timelen": return BitTimeLen;
                case "feast": return BitFeast;
                default: return BitWeek;
            }
        }

        private static string RangeLabel(string type)
        {
            switch (type)
            {
                case "timepart": return "时段打折";
                case "minute": return "分钟折算";
                case "timelen": return "时长打折";
                case "feast": return "节假日打折";
                default: return "星期打折";
            }
        }

        private static int CountRanges(SqlSession db, int kind, string type)
        {
            return db.ScalarInt("SELECT COUNT(1) FROM dbo." + SubTable(type) + " WHERE Discount_Kind = @kind",
                SqlSession.P("@kind", kind));
        }

        private static object OptionBits() => new[]
        {
            new { bit = 1, label = "客户类别打折", value = 1 },
            new { bit = 2, label = "时段打折", value = BitTimePart },
            new { bit = 3, label = "时长打折", value = BitTimeLen },
            new { bit = 4, label = "节假日打折", value = BitFeast },
            new { bit = 5, label = "星期打折", value = BitWeek },
            new { bit = 6, label = "分钟折算", value = BitMinute },
        };

        private static string OptionText(int option)
        {
            var parts = new List<string>();
            if ((option & 1) != 0) parts.Add("客户类别");
            if ((option & BitTimePart) != 0) parts.Add("时段");
            if ((option & BitTimeLen) != 0) parts.Add("时长");
            if ((option & BitFeast) != 0) parts.Add("节假日");
            if ((option & BitWeek) != 0) parts.Add("星期");
            if ((option & BitMinute) != 0) parts.Add("分钟折算");
            return parts.Count == 0 ? "未启用任何规则" : string.Join("、", parts);
        }

        private static void FillDerived(ConsumeDiscountRow row)
        {
            row.optionText = OptionText(row.option);
            row.ruleCount = row.timePartCount + row.minuteCount + row.timeLenCount + row.feastCount + row.weekCount;
        }

        /// <summary>方案基本信息校验：必填 → 数值区间 → 互斥选项。</summary>
        private static IHttpActionResult ValidateKind(SqlSession db, ConsumeDiscountRequest request, int? kind, out int option)
        {
            option = request.Option ?? 0;
            var name = ConsumeRules.TrimName(request.Name);
            if (name.Length == 0) return BsApi.BadRequest("方案名称不能为空");
            if (name.Length > 30) return BsApi.BadRequest("方案名称不得超过 30 个字符");

            var fund = request.DefaultFund ?? 0m;
            if (fund <= 0m) return BsApi.BadRequest("默认消费额必须大于 0");
            if (fund > 99999m) return BsApi.BadRequest("默认消费额不得超过 99999");

            var alarm = request.AlarmOverTime ?? 0;
            if (alarm < 0 || alarm > 1440) return BsApi.BadRequest("超时报警分钟数必须是 0 到 1440 的整数");

            if (request.IsLeastConsume)
            {
                var least = request.LeastFund ?? 0m;
                if (least < 0m) return BsApi.BadRequest("启用最低消费时，金额必须大于等于 0");
            }

            if ((option & BitTimePart) != 0 && (option & BitTimeLen) != 0)
                return BsApi.Fail((HttpStatusCode)409, "40406", "时段打折与时长打折不能同时启用，请取消其中一个");
            if ((option & BitMinute) != 0 && (option & BitTimeLen) != 0)
                return BsApi.Fail((HttpStatusCode)409, "40406", "分钟折算与时长打折不能同时启用，请取消其中一个");

            if (db != null)
            {
                var duplicated = kind.HasValue
                    ? db.ScalarInt("SELECT COUNT(1) FROM dbo.LH_DiscountKind WHERE Discount_Kind <> @kind AND REPLACE(RTRIM(LTRIM(Discount_Name)), N' ', N'') = @name",
                        SqlSession.P("@kind", kind.Value), SqlSession.P("@name", name.Replace(" ", string.Empty)))
                    : db.ScalarInt("SELECT COUNT(1) FROM dbo.LH_DiscountKind WHERE REPLACE(RTRIM(LTRIM(Discount_Name)), N' ', N'') = @name",
                        SqlSession.P("@name", name.Replace(" ", string.Empty)));
                if (duplicated > 0) return BsApi.Fail((HttpStatusCode)400, "40402", $"方案名称“{name}”已存在，请换一个名称");
            }

            return null;
        }

        /// <summary>区间校验：起止有序 → 折扣率 0–100 → 同类不重叠（时段按分钟化比较）。</summary>
        private static IHttpActionResult ValidateRanges(string type, List<ConsumeRangeRow> items)
        {
            switch (type)
            {
                case "timepart":
                {
                    foreach (var item in items)
                    {
                        var bgn = ConsumeRules.NormTime(item.bgn);
                        var end = ConsumeRules.NormTime(item.end);
                        if (bgn.Length == 0 || end.Length == 0) return BsApi.BadRequest("时段区间必须填写开始与结束时间（HH:MM）");
                        if (ConsumeRules.TimeMinutes(bgn) >= ConsumeRules.TimeMinutes(end))
                            return BsApi.BadRequest($"时段区间 {bgn}–{end} 的开始时间必须早于结束时间");
                        if (!IsRate(item.discountNum)) return BsApi.BadRequest($"时段区间 {bgn}–{end} 的折扣率必须在 0 到 100 之间");
                    }
                    return CheckOverlap(items.Select(item => (ConsumeRules.TimeMinutes(item.bgn), ConsumeRules.TimeMinutes(item.end))).ToList(), "时段");
                }
                case "minute":
                {
                    foreach (var item in items)
                    {
                        if ((item.bgnValue ?? 0) >= (item.endValue ?? 0)) return BsApi.BadRequest("分钟区间的开始值必须小于结束值");
                        if ((item.extra ?? 0) < 0) return BsApi.BadRequest("折算分钟必须大于等于 0");
                    }
                    return CheckOverlap(items.Select(item => (item.bgnValue ?? 0, item.endValue ?? 0)).ToList(), "分钟");
                }
                case "timelen":
                {
                    foreach (var item in items)
                    {
                        if ((item.bgnFloat ?? 0m) < 0m || (item.endFloat ?? 0m) < 0m) return BsApi.BadRequest("时长区间的起止值必须大于等于 0");
                        if ((item.bgnFloat ?? 0m) >= (item.endFloat ?? 0m)) return BsApi.BadRequest("时长区间的开始值必须小于结束值");
                        if (!IsRate(item.discountNum)) return BsApi.BadRequest("时长区间的折扣率必须在 0 到 100 之间");
                    }
                    return CheckOverlap(items.Select(item =>
                        ((int)Math.Round((item.bgnFloat ?? 0m) * 60m), (int)Math.Round((item.endFloat ?? 0m) * 60m))).ToList(), "时长");
                }
                case "feast":
                {
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var item in items)
                    {
                        var date = ConsumeRules.Trim(item.date);
                        if (!DateTime.TryParseExact(date, new[] { "yyyy-MM-dd", "yyyy/MM/dd", "yyyyMMdd" },
                                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                            return BsApi.BadRequest($"节假日日期“{date}”格式不正确，应为 yyyy-MM-dd");
                        if (!IsRate(item.discountNum)) return BsApi.BadRequest($"节假日 {date} 的折扣率必须在 0 到 100 之间");
                        var key = parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        if (!seen.Add(key)) return BsApi.Fail((HttpStatusCode)409, "40407", $"节假日 {key} 重复，请先合并后再保存");
                    }
                    return null;
                }
                default:
                {
                    var seen = new HashSet<int>();
                    foreach (var item in items)
                    {
                        var week = item.weekNo ?? 0;
                        if (week < 1 || week > 7) return BsApi.BadRequest("星期必须是 1 到 7");
                        if (!IsRate(item.discountNum)) return BsApi.BadRequest("星期折扣率必须在 0 到 100 之间");
                        if (!seen.Add(week)) return BsApi.Fail((HttpStatusCode)409, "40407", $"星期 {week} 重复，请先合并后再保存");
                    }
                    return null;
                }
            }
        }

        private static IHttpActionResult CheckOverlap(List<(int bgn, int end)> ranges, string label)
        {
            var ordered = ranges.OrderBy(range => range.bgn).ToList();
            for (var i = 1; i < ordered.Count; i++)
            {
                if (ordered[i].bgn < ordered[i - 1].end)
                    return BsApi.Fail((HttpStatusCode)409, "40407", $"{label}区间存在重叠（{ordered[i - 1].bgn}–{ordered[i - 1].end} 与 {ordered[i].bgn}–{ordered[i].end}），请修正后再保存");
            }
            return null;
        }

        private static bool IsRate(int? value) => value.HasValue && value.Value >= 0 && value.Value <= 100;
    }

    public class ConsumeDiscountRow
    {
        public int kind { get; set; }
        public string name { get; set; }
        public decimal defaultFund { get; set; }
        public int alarmOverTime { get; set; }
        public int option { get; set; }
        public bool isLeastConsume { get; set; }
        public decimal leastFund { get; set; }
        public string remark { get; set; }
        public bool enabled { get; set; }
        public int mocCount { get; set; }
        public int timePartCount { get; set; }
        public int minuteCount { get; set; }
        public int timeLenCount { get; set; }
        public int feastCount { get; set; }
        public int weekCount { get; set; }
        public int ruleCount { get; set; }
        public string optionText { get; set; }
    }

    public class ConsumeRangeRow
    {
        public int idKey { get; set; }
        public string repastNo { get; set; }
        public string bgn { get; set; }
        public string end { get; set; }
        public int? discountNum { get; set; }
        public int? bgnValue { get; set; }
        public int? endValue { get; set; }
        public int? extra { get; set; }
        public decimal? bgnFloat { get; set; }
        public decimal? endFloat { get; set; }
        public string date { get; set; }
        public int? weekNo { get; set; }
        public string remark { get; set; }
    }

    public class ConsumeDiscountRequest
    {
        public string Name { get; set; }
        public decimal? DefaultFund { get; set; }
        public int? AlarmOverTime { get; set; }
        public int? Option { get; set; }
        public bool IsLeastConsume { get; set; }
        public decimal? LeastFund { get; set; }
        public string Remark { get; set; }
        public bool? Enabled { get; set; }
        /// <summary>取消勾选导致区间被删除时的确认标记</summary>
        public bool ConfirmRemoveRanges { get; set; }
    }

    public class ConsumeRangeReplaceRequest
    {
        public List<ConsumeRangeRow> Items { get; set; }
    }
}
