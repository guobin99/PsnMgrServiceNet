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
    /// 餐别设置：SF_Repast。编号取数值最大值加一（字符串 MAX 会在 009→010 处出错），
    /// 时段重叠只提示不阻断（现场存在午餐与加班餐并行的情况，文档 V508）。
    /// </summary>
    [RoutePrefix("api/consume/repasts")]
    public class BsConsumeRepastsController : BsConsumeControllerBase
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

        /// <summary>GET api/consume/repasts：列表，支持关键字与启停筛选。</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("consume:repast:view")]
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
                where += " AND (Repast_No LIKE @key OR Repast_Name LIKE @key)";
                parameters.Add(SqlSession.P("@key", "%" + ConsumeRules.Trim(keyword) + "%"));
            }
            if (enabled.HasValue)
            {
                where += " AND ISNULL(BS_Is_Enable, 1) = @enabled";
                parameters.Add(SqlSession.P("@enabled", enabled.Value ? 1 : 0));
            }

            var items = db.Query<ConsumeRepastRow>(@"
    SELECT Repast_No AS repastNo, Repast_Name AS repastName, Bgn_Time AS bgnTime, End_Time AS endTime,
           Price AS price, limit_times AS limitTimes, limit_funds AS limitFunds, second_price AS secondPrice,
           Remark AS remark, ISNULL(BS_Is_Enable, 1) AS enabled, ISNULL(BS_Sort_No, 0) AS sortNo
      FROM dbo.SF_Repast" + where + @"
     ORDER BY ISNULL(BS_Sort_No, 0), Repast_No", parameters.ToArray());

            // 时段补零展示，并把跨天标记交给前端渲染（不写库，避免改动 CS 口径）
            foreach (var item in items)
            {
                item.bgnTime = ConsumeRules.NormTime(item.bgnTime);
                item.endTime = ConsumeRules.NormTime(item.endTime);
                item.crossDay = ConsumeRules.TimeMinutes(item.endTime) <= ConsumeRules.TimeMinutes(item.bgnTime);
            }

            return BsApi.Ok(new
            {
                total = items.Count,
                items = items.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
            });
        }

        /// <summary>GET api/consume/repasts/timeline：当日时段排布与重叠检测（只读视图）。</summary>
        [HttpGet]
        [Route("timeline")]
        [BsRequire("consume:repast:view")]
        public IHttpActionResult Timeline()
        {
            var db = OpenDb();
            var items = db.Query<ConsumeRepastRow>(@"
    SELECT Repast_No AS repastNo, Repast_Name AS repastName, Bgn_Time AS bgnTime, End_Time AS endTime, Price AS price,
           ISNULL(BS_Is_Enable, 1) AS enabled
      FROM dbo.SF_Repast WHERE ISNULL(BS_Is_Enable, 1) = 1 ORDER BY Repast_No");

            var lanes = items.Select(item => new ConsumeRepastLane
            {
                repastNo = item.repastNo,
                repastName = item.repastName,
                bgnMinute = ConsumeRules.TimeMinutes(item.bgnTime),
                endMinute = ConsumeRules.TimeMinutes(item.endTime),
                bgnTime = ConsumeRules.NormTime(item.bgnTime),
                endTime = ConsumeRules.NormTime(item.endTime),
                price = item.price,
            }).ToList();

            var overlaps = new List<object>();
            for (var i = 0; i < lanes.Count; i++)
            {
                for (var j = i + 1; j < lanes.Count; j++)
                {
                    var a = lanes[i];
                    var b = lanes[j];
                    if (a.bgnMinute == a.endMinute || b.bgnMinute == b.endMinute) continue;
                    if (a.bgnMinute < b.endMinute && b.bgnMinute < a.endMinute)
                    {
                        overlaps.Add(new
                        {
                            left = a.repastNo,
                            leftName = a.repastName,
                            right = b.repastNo,
                            rightName = b.repastName,
                            message = $"与 {b.repastNo} {b.repastName} {b.bgnTime}–{b.endTime} 重叠",
                        });
                    }
                }
            }

            return BsApi.Ok(new { items = lanes, overlaps, overlapsCount = overlaps.Count });
        }

        /// <summary>POST api/consume/repasts：新增餐别，事务内发号。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("consume:repast:create")]
        public IHttpActionResult Create(ConsumeRepastRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var name = ConsumeRules.TrimName(request.RepastName);
            if (name.Length == 0) return BsApi.BadRequest("餐别名称不能为空");
            if (name.Length > 20) return BsApi.BadRequest("餐别名称不得超过 20 个字符");

            var bgn = ConsumeRules.NormTime(request.BgnTime);
            var end = ConsumeRules.NormTime(request.EndTime);
            if (bgn.Length == 0 || end.Length == 0) return BsApi.BadRequest("开始时间与结束时间必填，格式为 HH:MM");
            if (ConsumeRules.TimeMinutes(bgn) > ConsumeRules.TimeMinutes(end) && !request.CrossDay)
                return BsApi.BadRequest("开始时间晚于结束时间，如需夜宵这类跨零点餐别，请勾选“跨天”");

            var price = request.Price ?? 0m;
            if (!ConsumeRules.IsValidMoney(price, 0m, 99999m)) return BsApi.BadRequest("单价必须在 0 到 99999 之间");
            var secondPrice = request.SecondPrice ?? 0m;
            if (!ConsumeRules.IsValidMoney(secondPrice, 0m, price * 2m)) return BsApi.BadRequest("第二价格必须在 0 到单价的两倍之间");
            var limitTimes = request.LimitTimes ?? 999;
            if (limitTimes < 1 || limitTimes > 999) return BsApi.BadRequest("限次必须是 1 到 999 的整数");
            var limitFunds = request.LimitFunds ?? 99999m;
            if (!ConsumeRules.IsValidMoney(limitFunds, 0m, 99999m)) return BsApi.BadRequest("限额必须在 0 到 99999 之间");

            var db = OpenDb();
            db.Begin();
            try
            {
                var duplicated = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.SF_Repast WHERE REPLACE(RTRIM(LTRIM(Repast_Name)), N' ', N'') = @name",
                    SqlSession.P("@name", name.Replace(" ", string.Empty)));
                if (duplicated > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40402", $"餐别名称“{name}”已存在，请换一个名称");
                }

                // 字符串编号必须先 CAST 成整数再取最大值，否则 009 会排在 010 之后
                var next = db.ScalarInt(
                    "SELECT ISNULL(MAX(CAST(Repast_No AS INT)), 0) + 1 FROM dbo.SF_Repast WITH (UPDLOCK, HOLDLOCK)");
                if (next > 999)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40406", "餐别编号已用尽（上限 999），请联系实施人员");
                }
                var repastNo = next.ToString("000");

                db.Exec(@"INSERT INTO dbo.SF_Repast (Repast_No, Repast_Name, Bgn_Time, End_Time, Price, Remark, limit_times, limit_funds, second_price, BS_Is_Enable, BS_Sort_No)
    VALUES (@no, @name, @bgn, @end, @price, @remark, @times, @funds, @second, @enabled, @sort)",
                    SqlSession.P("@no", repastNo),
                    SqlSession.P("@name", name),
                    SqlSession.P("@bgn", bgn),
                    SqlSession.P("@end", end),
                    SqlSession.P("@price", price),
                    SqlSession.P("@remark", ConsumeRules.Cut(request.Remark, 20)),
                    SqlSession.P("@times", limitTimes),
                    SqlSession.P("@funds", limitFunds),
                    SqlSession.P("@second", secondPrice),
                    SqlSession.P("@enabled", request.Enabled == false ? 0 : 1),
                    SqlSession.P("@sort", request.SortNo ?? next));

                ConsumeLog.Write(db, "SF_Repast", repastNo, "CREATE", null, null,
                    $"新增餐别 {repastNo} {name}（{bgn}–{end}，单价 {price.ToString("0.00", CultureInfo.InvariantCulture)}）",
                    CurrentUser, ClientIp);
                db.Commit();

                return BsApi.Ok(new
                {
                    repastNo,
                    repastName = name,
                    overlaps = FindOverlaps(db, repastNo, bgn, end),
                });
            }
            catch
            {
                db.Rollback();
                throw;
            }
        }

        /// <summary>PUT api/consume/repasts/{repastNo}：修改餐别。</summary>
        [HttpPut]
        [Route("{repastNo}")]
        [BsRequire("consume:repast:update")]
        public IHttpActionResult Update(string repastNo, ConsumeRepastRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var no = ConsumeRules.Trim(repastNo);
            var name = ConsumeRules.TrimName(request.RepastName);
            if (name.Length == 0) return BsApi.BadRequest("餐别名称不能为空");
            if (name.Length > 20) return BsApi.BadRequest("餐别名称不得超过 20 个字符");

            var bgn = ConsumeRules.NormTime(request.BgnTime);
            var end = ConsumeRules.NormTime(request.EndTime);
            if (bgn.Length == 0 || end.Length == 0) return BsApi.BadRequest("开始时间与结束时间必填，格式为 HH:MM");
            if (ConsumeRules.TimeMinutes(bgn) > ConsumeRules.TimeMinutes(end) && !request.CrossDay)
                return BsApi.BadRequest("开始时间晚于结束时间，如需夜宵这类跨零点餐别，请勾选“跨天”");

            var price = request.Price ?? 0m;
            if (!ConsumeRules.IsValidMoney(price, 0m, 99999m)) return BsApi.BadRequest("单价必须在 0 到 99999 之间");
            var secondPrice = request.SecondPrice ?? 0m;
            if (!ConsumeRules.IsValidMoney(secondPrice, 0m, price * 2m)) return BsApi.BadRequest("第二价格必须在 0 到单价的两倍之间");
            var limitTimes = request.LimitTimes ?? 999;
            if (limitTimes < 1 || limitTimes > 999) return BsApi.BadRequest("限次必须是 1 到 999 的整数");
            var limitFunds = request.LimitFunds ?? 99999m;
            if (!ConsumeRules.IsValidMoney(limitFunds, 0m, 99999m)) return BsApi.BadRequest("限额必须在 0 到 99999 之间");

            var db = OpenDb();
            var current = db.QuerySingle<ConsumeRepastRow>(
                "SELECT Repast_No AS repastNo, Repast_Name AS repastName, Bgn_Time AS bgnTime, End_Time AS endTime, Price AS price, ISNULL(BS_Sort_No,0) AS sortNo FROM dbo.SF_Repast WHERE Repast_No = @no",
                SqlSession.P("@no", no));
            if (current == null) return BsApi.Fail((HttpStatusCode)404, "40404", "餐别不存在，可能已被他人删除");

            db.Begin();
            try
            {
                var duplicated = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.SF_Repast WHERE Repast_No <> @no AND REPLACE(RTRIM(LTRIM(Repast_Name)), N' ', N'') = @name",
                    SqlSession.P("@no", no), SqlSession.P("@name", name.Replace(" ", string.Empty)));
                if (duplicated > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40402", $"餐别名称“{name}”已存在，请换一个名称");
                }

                db.Exec(@"UPDATE dbo.SF_Repast
       SET Repast_Name = @name, Bgn_Time = @bgn, End_Time = @end, Price = @price, Remark = @remark,
           limit_times = @times, limit_funds = @funds, second_price = @second, BS_Sort_No = @sort
     WHERE Repast_No = @no",
                    SqlSession.P("@name", name),
                    SqlSession.P("@bgn", bgn),
                    SqlSession.P("@end", end),
                    SqlSession.P("@price", price),
                    SqlSession.P("@remark", ConsumeRules.Cut(request.Remark, 20)),
                    SqlSession.P("@times", limitTimes),
                    SqlSession.P("@funds", limitFunds),
                    SqlSession.P("@second", secondPrice),
                    SqlSession.P("@sort", request.SortNo ?? current.sortNo),
                    SqlSession.P("@no", no));

                if (!string.Equals(current.repastName, name, StringComparison.Ordinal))
                    ConsumeLog.Write(db, "SF_Repast", no, "UPDATE", "Repast_Name", current.repastName, name, CurrentUser, ClientIp);
                if (!string.Equals(ConsumeRules.NormTime(current.bgnTime), bgn, StringComparison.Ordinal)
                    || !string.Equals(ConsumeRules.NormTime(current.endTime), end, StringComparison.Ordinal))
                    ConsumeLog.Write(db, "SF_Repast", no, "UPDATE", "Bgn_Time/End_Time",
                        ConsumeRules.NormTime(current.bgnTime) + "–" + ConsumeRules.NormTime(current.endTime), bgn + "–" + end,
                        CurrentUser, ClientIp);
                if (current.price != price)
                    ConsumeLog.Write(db, "SF_Repast", no, "UPDATE", "Price",
                        current.price.ToString("0.00", CultureInfo.InvariantCulture), price.ToString("0.00", CultureInfo.InvariantCulture),
                        CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            // 价格/时段变更后重新下发受影响终端；下发失败不回滚资料
            var taskNo = CreateRepastSyncTask(db, no);

            BsAudit.Log("consume-repast", "update", "repast", no, current, new { name, price });
            return BsApi.Ok(new
            {
                repastNo = no,
                repastName = name,
                overlaps = FindOverlaps(db, no, bgn, end),
                syncTaskNo = taskNo,
                syncHint = taskNo == null ? null : "餐别已保存，相关终端已排入下发队列",
                priceHint = current.price != price ? "价格变更自下次生效，历史流水按原价保留" : null,
            });
        }

        /// <summary>PATCH api/consume/repasts/{repastNo}/status：启用或停用。</summary>
        [HttpPatch]
        [Route("{repastNo}/status")]
        [BsRequire("consume:repast:update")]
        public IHttpActionResult SetStatus(string repastNo, ConsumeStatusRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var no = ConsumeRules.Trim(repastNo);

            var db = OpenDb();
            var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.SF_Repast WHERE Repast_No = @no", SqlSession.P("@no", no)) > 0;
            if (!exists) return BsApi.Fail((HttpStatusCode)404, "40404", "餐别不存在，可能已被他人删除");

            if (!request.Enabled)
            {
                var usage = ConsumeRef.RepastUsage(db, no);
                if (usage.Count > 0 && !request.Force)
                    return BsApi.Fail((HttpStatusCode)409, "40406", $"该餐别仍在每日菜品排布中使用（{string.Join("、", usage)}），停用后终端将不再售卖；确认停用请再次提交");
            }

            db.Begin();
            try
            {
                db.Exec("UPDATE dbo.SF_Repast SET BS_Is_Enable = @enabled WHERE Repast_No = @no",
                    SqlSession.P("@enabled", request.Enabled ? 1 : 0), SqlSession.P("@no", no));
                ConsumeLog.Write(db, "SF_Repast", no, "STATUS", "BS_Is_Enable",
                    request.Enabled ? "0" : "1", request.Enabled ? "1" : "0", CurrentUser, ClientIp, request.Reason);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-repast", request.Enabled ? "enable" : "disable", "repast", no, null, null);
            return BsApi.Ok(new { repastNo = no, enabled = request.Enabled });
        }

        /// <summary>DELETE api/consume/repasts/{repastNo}：删除餐别，被引用时拒绝。</summary>
        [HttpDelete]
        [Route("{repastNo}")]
        [BsRequire("consume:repast:delete")]
        public IHttpActionResult Delete(string repastNo)
        {
            var no = ConsumeRules.Trim(repastNo);
            var db = OpenDb();
            db.Begin();
            try
            {
                var current = db.QuerySingle<ConsumeRepastRow>(
                    "SELECT Repast_No AS repastNo, Repast_Name AS repastName FROM dbo.SF_Repast WITH (UPDLOCK) WHERE Repast_No = @no",
                    SqlSession.P("@no", no));
                if (current == null)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)404, "40404", "餐别不存在，可能已被他人删除");
                }

                var refs = ConsumeRef.RepastRefs(db, no);
                if (refs.Count > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)409, "40403", $"该餐别被引用（{string.Join("、", refs)}），不能删除；如需下线请改为停用");
                }

                db.Exec("DELETE FROM dbo.SF_Repast WHERE Repast_No = @no", SqlSession.P("@no", no));
                ConsumeLog.Write(db, "SF_Repast", no, "DELETE", null, current.repastName, null, CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-repast", "delete", "repast", no, null, null);
            return BsApi.Ok(new { repastNo = no });
        }

        /// <summary>时段重叠检测，结果只提示不阻断。</summary>
        private static List<string> FindOverlaps(SqlSession db, string repastNo, string bgn, string end)
        {
            var start = ConsumeRules.TimeMinutes(bgn);
            var finish = ConsumeRules.TimeMinutes(end);
            var result = new List<string>();
            if (start == finish) return result;

            var others = db.Query<ConsumeRepastRow>(@"
    SELECT Repast_No AS repastNo, Repast_Name AS repastName, Bgn_Time AS bgnTime, End_Time AS endTime
      FROM dbo.SF_Repast WHERE Repast_No <> @no AND ISNULL(BS_Is_Enable, 1) = 1", SqlSession.P("@no", repastNo));
            foreach (var other in others)
            {
                var otherStart = ConsumeRules.TimeMinutes(other.bgnTime);
                var otherFinish = ConsumeRules.TimeMinutes(other.endTime);
                if (otherStart == otherFinish) continue;
                if (start < otherFinish && otherStart < finish)
                    result.Add($"与 {other.repastNo} {other.repastName} {ConsumeRules.NormTime(other.bgnTime)}–{ConsumeRules.NormTime(other.endTime)} 重叠");
            }
            return result;
        }

        /// <summary>餐别变更影响终端计价，需下发使用该餐别配置的终端。</summary>
        private static string CreateRepastSyncTask(SqlSession db, string repastNo)
        {
            var mocNos = db.Query<ConsumeCodeRow>(
                    "SELECT DISTINCT Moc_No AS code FROM dbo.SF_MocConsumeMode WHERE Repast_No = @no AND Moc_No IS NOT NULL",
                    SqlSession.P("@no", repastNo))
                .Select(r => ConsumeRules.Trim(r.code)).Where(code => code.Length > 0).ToList();
            if (mocNos.Count == 0) return null;
            return ConsumeSync.CreateTask(db, ConsumeSync.TypeDish, "SF_Repast", repastNo, mocNos,
                null, "餐别时段或单价变更");
        }
    }

    public class ConsumeRepastRow
    {
        public string repastNo { get; set; }
        public string repastName { get; set; }
        public string bgnTime { get; set; }
        public string endTime { get; set; }
        public decimal price { get; set; }
        public int limitTimes { get; set; }
        public decimal limitFunds { get; set; }
        public decimal secondPrice { get; set; }
        public string remark { get; set; }
        public bool enabled { get; set; }
        public int sortNo { get; set; }
        public bool crossDay { get; set; }
    }

    public class ConsumeRepastLane
    {
        public string repastNo { get; set; }
        public string repastName { get; set; }
        public string bgnTime { get; set; }
        public string endTime { get; set; }
        public int bgnMinute { get; set; }
        public int endMinute { get; set; }
        public decimal price { get; set; }
    }

    public class ConsumeRepastRequest
    {
        public string RepastName { get; set; }
        public string BgnTime { get; set; }
        public string EndTime { get; set; }
        public bool CrossDay { get; set; }
        public decimal? Price { get; set; }
        public decimal? SecondPrice { get; set; }
        public int? LimitTimes { get; set; }
        public decimal? LimitFunds { get; set; }
        public string Remark { get; set; }
        public int? SortNo { get; set; }
        public bool? Enabled { get; set; }
    }
}
