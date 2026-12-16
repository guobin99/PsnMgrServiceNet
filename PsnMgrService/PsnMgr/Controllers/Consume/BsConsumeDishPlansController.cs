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
    /// 每日菜品设置：XF_WareInWeek 的“星期 + 餐别 + 菜品”排布。
    /// 食堂维度使用 Area_No（可空，空值即“通用”，与微信订餐端及 CS 行为一致）；
    /// 单元格保存为“全量替换”语义，单事务内先锁维度再增删，避免两人同时编辑产生交叉结果。
    /// </summary>
    [RoutePrefix("api/consume/dish-plans")]
    public class BsConsumeDishPlansController : BsConsumeControllerBase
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

        private static readonly string[] WeekNames = { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };

        /// <summary>GET api/consume/dish-plans：按食堂与周次取矩阵。</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("consume:dailyDish:view")]
        public IHttpActionResult Matrix(string areaNo = null, int weekNo = 1, string date = null)
        {
            if (weekNo < 1 || weekNo > 7) return BsApi.BadRequest("星期必须是 1 到 7");
            var area = ConsumeRules.Trim(areaNo);

            var db = OpenDb();
            var repasts = db.Query<ConsumeRepastRow>(@"
    SELECT Repast_No AS repastNo, Repast_Name AS repastName, Bgn_Time AS bgnTime, End_Time AS endTime,
           ISNULL(BS_Is_Enable, 1) AS enabled
      FROM dbo.SF_Repast ORDER BY ISNULL(BS_Sort_No, 0), Repast_No");
            foreach (var repast in repasts)
            {
                repast.bgnTime = ConsumeRules.NormTime(repast.bgnTime);
                repast.endTime = ConsumeRules.NormTime(repast.endTime);
            }

            var rows = LoadRows(db, area, weekNo, out var disabledCount);

            var cells = repasts.Select(repast =>
            {
                var items = rows.Where(row => string.Equals(row.repastNo, repast.repastNo, StringComparison.Ordinal)).ToList();
                return new
                {
                    areaNo = area,
                    weekNo,
                    repastNo = repast.repastNo,
                    repastName = repast.repastName,
                    count = items.Count,
                    items = items.Select(item => new
                    {
                        wareId = item.wareId,
                        wareNo = item.wareNo,
                        wareName = item.wareName,
                        price = item.price,
                        enabled = item.enabled,
                        duplicated = item.duplicated,
                        remark = item.remark,
                    }).ToList(),
                    empty = items.Count == 0,
                };
            }).ToList();

            var weekDate = ParseDate(date) ?? DateTime.Today;
            var monday = weekDate.Date.AddDays(-(((int)weekDate.DayOfWeek + 6) % 7));

            return BsApi.Ok(new
            {
                areaNo = area,
                weekNo,
                weekName = WeekNames[weekNo - 1],
                weekStart = monday.AddDays(weekNo - 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                repasts = repasts.Select(r => new { r.repastNo, r.repastName, r.bgnTime, r.endTime, r.enabled }),
                cells,
                disabledCount,
                disabledHint = disabledCount == 0 ? null : $"本格有 {disabledCount} 个菜品已停用，未计入终端售卖清单",
                duplicateHint = rows.Any(row => row.duplicated) ? "存在重复排布（同星期、同餐别、同菜品），建议执行一键去重" : null,
            });
        }

        /// <summary>PUT api/consume/dish-plans/cell：保存某食堂某星期某餐别的完整菜品集合。</summary>
        [HttpPut]
        [Route("cell")]
        [BsRequire("consume:dailyDish:update")]
        public IHttpActionResult SaveCell(ConsumeDishCellRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            if (request.WeekNo < 1 || request.WeekNo > 7) return BsApi.BadRequest("星期必须是 1 到 7");
            var repastNo = ConsumeRules.Trim(request.RepastNo);
            if (repastNo.Length == 0) return BsApi.BadRequest("请选择餐别");

            var wareIds = (request.WareIds ?? new List<int>()).Where(id => id > 0).Distinct().ToList();
            if (wareIds.Count > ConsumeRules.DishCellLimit)
                return BsApi.BadRequest($"单日单餐别菜品数不得超过 {ConsumeRules.DishCellLimit} 个");

            var area = ConsumeRules.Trim(request.AreaNo);

            var db = OpenDb();
            var repastExists = db.ScalarInt("SELECT COUNT(1) FROM dbo.SF_Repast WHERE Repast_No = @no", SqlSession.P("@no", repastNo)) > 0;
            if (!repastExists) return BsApi.BadRequest($"餐别 {repastNo} 不存在，请刷新后重试");

            if (wareIds.Count > 0)
            {
                var idList = string.Join(",", wareIds.Select(id => id.ToString(CultureInfo.InvariantCulture)));
                var valid = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.XF_WareInfo WHERE System_No = 'SF' AND Ware_ID IN (" + idList + ")");
                if (valid != wareIds.Count)
                    return BsApi.BadRequest("所选菜品中有记录已被删除，请刷新后重新选择");
            }

            var weekDate = ParseDate(request.Date) ?? DateTime.Today;

            db.Begin();
            try
            {
                // 先按维度加锁，保证“全量替换”在并发下不会交叉
                var existing = db.Query<ConsumeDishRow>(@"
    SELECT ID_KEY AS idKey, Ware_ID AS wareId FROM dbo.XF_WareInWeek WITH (UPDLOCK, HOLDLOCK)
     WHERE ISNULL(Area_No, '') = @area AND Ware_Week = @week AND ISNULL(Repast_No, '') = @repast",
                    SqlSession.P("@area", area), SqlSession.P("@week", request.WeekNo), SqlSession.P("@repast", repastNo));

                var keep = existing.Where(row => wareIds.Contains(row.wareId)).Select(row => row.idKey).ToList();
                var removeIds = existing.Where(row => !wareIds.Contains(row.wareId)).Select(row => row.idKey).ToList();
                if (removeIds.Count > 0)
                {
                    db.Exec("DELETE FROM dbo.XF_WareInWeek WHERE ID_KEY IN (" +
                            string.Join(",", removeIds.Select(id => id.ToString(CultureInfo.InvariantCulture))) + ")");
                }

                var existingWareIds = existing.Select(row => row.wareId).ToHashSet();
                var added = 0;
                foreach (var wareId in wareIds.Where(id => !existingWareIds.Contains(id)))
                {
                    db.Exec(@"INSERT INTO dbo.XF_WareInWeek (Ware_Date, Ware_Week, Ware_ID, Repast_No, Remark, Area_No)
    VALUES (@date, @week, @ware, @repast, NULL, @area)",
                        SqlSession.P("@date", weekDate),
                        SqlSession.P("@week", request.WeekNo),
                        SqlSession.P("@ware", wareId),
                        SqlSession.P("@repast", repastNo),
                        SqlSession.P("@area", area));
                    added++;
                }

                ConsumeLog.Write(db, "XF_WareInWeek",
                    (area.Length == 0 ? "通用" : area) + "/" + request.WeekNo + "/" + repastNo,
                    "UPDATE", "Ware_ID",
                    string.Join(",", existing.Select(row => row.wareId.ToString(CultureInfo.InvariantCulture))),
                    string.Join(",", wareIds.Select(id => id.ToString(CultureInfo.InvariantCulture))),
                    CurrentUser, ClientIp, $"新增 {added} 条、移除 {removeIds.Count} 条并保留 {keep.Count} 条");
                db.Commit();

                // 每日菜品影响终端可售清单，需下发
                var taskNo = ConsumeSync.CreateTask(db, ConsumeSync.TypeDish, "XF_WareInWeek",
                    (area.Length == 0 ? "COMMON" : area) + "/" + request.WeekNo + "/" + repastNo,
                    ConsumeSync.TargetMocs(db, area.Length == 0 ? null : area),
                    CurrentUser, "每日菜品变更");

                BsAudit.Log("consume-dish", "save-cell", "wareinweek", area + "/" + request.WeekNo + "/" + repastNo, null, new { count = wareIds.Count });
                return BsApi.Ok(new { added, removed = removeIds.Count, kept = keep.Count, count = wareIds.Count, syncTaskNo = taskNo });
            }
            catch
            {
                db.Rollback();
                throw;
            }
        }

        /// <summary>DELETE api/consume/dish-plans/cell：清空某格。</summary>
        [HttpDelete]
        [Route("cell")]
        [BsRequire("consume:dailyDish:update")]
        public IHttpActionResult ClearCell(string areaNo = null, int weekNo = 0, string repastNo = null)
        {
            if (weekNo < 1 || weekNo > 7) return BsApi.BadRequest("星期必须是 1 到 7");
            var repast = ConsumeRules.Trim(repastNo);
            if (repast.Length == 0) return BsApi.BadRequest("请选择餐别");
            var area = ConsumeRules.Trim(areaNo);

            var db = OpenDb();
            db.Begin();
            try
            {
                var before = db.Query<ConsumeDishRow>(@"
    SELECT ID_KEY AS idKey, Ware_ID AS wareId FROM dbo.XF_WareInWeek WITH (UPDLOCK, HOLDLOCK)
     WHERE ISNULL(Area_No, '') = @area AND Ware_Week = @week AND ISNULL(Repast_No, '') = @repast",
                    SqlSession.P("@area", area), SqlSession.P("@week", weekNo), SqlSession.P("@repast", repast));

                var affected = db.Exec(@"
    DELETE FROM dbo.XF_WareInWeek
     WHERE ISNULL(Area_No, '') = @area AND Ware_Week = @week AND ISNULL(Repast_No, '') = @repast",
                    SqlSession.P("@area", area), SqlSession.P("@week", weekNo), SqlSession.P("@repast", repast));

                ConsumeLog.Write(db, "XF_WareInWeek", (area.Length == 0 ? "通用" : area) + "/" + weekNo + "/" + repast,
                    "UPDATE", "Ware_ID",
                    string.Join(",", before.Select(row => row.wareId.ToString(CultureInfo.InvariantCulture))), string.Empty,
                    CurrentUser, ClientIp, $"清空该格，移除 {affected} 条");
                db.Commit();

                BsAudit.Log("consume-dish", "clear-cell", "wareinweek", area + "/" + weekNo + "/" + repast, null, null);
                return BsApi.Ok(new { affected });
            }
            catch
            {
                db.Rollback();
                throw;
            }
        }

        /// <summary>POST api/consume/dish-plans/copy：复制（日、周、跨食堂），逐格一个事务。</summary>
        [HttpPost]
        [Route("copy")]
        [BsRequire("consume:dailyDish:update")]
        public IHttpActionResult Copy(ConsumeDishCopyRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            if (request.FromWeekNo < 1 || request.FromWeekNo > 7) return BsApi.BadRequest("源星期必须是 1 到 7");
            if (request.ToWeekNo < 1 || request.ToWeekNo > 7) return BsApi.BadRequest("目标星期必须是 1 到 7");
            if (request.FromWeekNo == request.ToWeekNo
                && string.Equals(ConsumeRules.Trim(request.FromAreaNo), ConsumeRules.Trim(request.ToAreaNo), StringComparison.Ordinal)
                && string.Equals(ConsumeRules.Trim(request.FromRepastNo), ConsumeRules.Trim(request.ToRepastNo), StringComparison.Ordinal))
                return BsApi.BadRequest("源与目标相同，无需复制");

            var fromArea = ConsumeRules.Trim(request.FromAreaNo);
            var toArea = ConsumeRules.Trim(request.ToAreaNo);
            var fromRepast = ConsumeRules.Trim(request.FromRepastNo);
            var toRepast = ConsumeRules.Trim(request.ToRepastNo);

            var db = OpenDb();
            var source = LoadRows(db, fromArea, request.FromWeekNo, out _);
            if (fromRepast.Length > 0) source = source.Where(row => string.Equals(row.repastNo, fromRepast, StringComparison.Ordinal)).ToList();
            if (source.Count == 0) return BsApi.Fail((HttpStatusCode)400, "40404", "源单元格没有菜品，无法复制");

            // 目标格按“源餐别 → 目标餐别”映射，未指定目标餐别时保持原餐别
            var groups = source.GroupBy(row => toRepast.Length > 0 ? toRepast : ConsumeRules.Trim(row.repastNo))
                .Where(group => group.Key.Length > 0)
                .ToList();

            var copiedCells = 0;
            var copiedRows = 0;
            var skipped = new List<object>();
            var weekDate = ParseDate(request.Date) ?? DateTime.Today;

            foreach (var group in groups)
            {
                db.Begin();
                try
                {
                    var existing = db.Query<ConsumeDishRow>(@"
    SELECT ID_KEY AS idKey, Ware_ID AS wareId FROM dbo.XF_WareInWeek WITH (UPDLOCK, HOLDLOCK)
     WHERE ISNULL(Area_No, '') = @area AND Ware_Week = @week AND ISNULL(Repast_No, '') = @repast",
                        SqlSession.P("@area", toArea), SqlSession.P("@week", request.ToWeekNo), SqlSession.P("@repast", group.Key));

                    if (existing.Count > 0 && !request.Overwrite)
                    {
                        db.Rollback();
                        skipped.Add(new { repastNo = group.Key, message = "目标格已有菜品，未勾选覆盖" });
                        continue;
                    }

                    var existingWareIds = existing.Select(row => row.wareId).ToHashSet();
                    var added = 0;
                    foreach (var row in group.Where(row => !existingWareIds.Contains(row.wareId)))
                    {
                        db.Exec(@"INSERT INTO dbo.XF_WareInWeek (Ware_Date, Ware_Week, Ware_ID, Repast_No, Remark, Area_No)
    VALUES (@date, @week, @ware, @repast, NULL, @area)",
                            SqlSession.P("@date", weekDate),
                            SqlSession.P("@week", request.ToWeekNo),
                            SqlSession.P("@ware", row.wareId),
                            SqlSession.P("@repast", group.Key),
                            SqlSession.P("@area", toArea));
                        added++;
                    }

                    ConsumeLog.Write(db, "XF_WareInWeek", (toArea.Length == 0 ? "通用" : toArea) + "/" + request.ToWeekNo + "/" + group.Key,
                        "UPDATE", "Ware_ID", null,
                        string.Join(",", group.Select(row => row.wareId.ToString(CultureInfo.InvariantCulture))),
                        CurrentUser, ClientIp,
                        $"从 {(fromArea.Length == 0 ? "通用" : fromArea)}/{request.FromWeekNo}/{ConsumeRules.Trim(group.First().repastNo)} 复制，新增 {added} 条");
                    db.Commit();

                    copiedCells++;
                    copiedRows += added;
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }

            var hint = (fromArea.Length == 0 && toArea.Length > 0)
                ? $"已把通用菜单复制为 {toArea} 的专属菜单，共生成 {copiedRows} 条记录"
                : null;

            BsAudit.Log("consume-dish", "copy", "wareinweek", fromArea + "→" + toArea, null, new { copiedCells, copiedRows });
            return BsApi.Ok(new { copiedCells, copiedRows, skipped, hint });
        }

        /// <summary>POST api/consume/dish-plans/dedupe：去重治理（保留最早一条），需显式确认。</summary>
        [HttpPost]
        [Route("dedupe")]
        [BsRequire("consume:dailyDish:update")]
        public IHttpActionResult Dedupe(ConsumeDishDedupeRequest request)
        {
            if (request == null || !request.Confirm) return BsApi.BadRequest("去重属于治理动作，请确认后再执行");
            var area = request.AreaNo == null ? null : ConsumeRules.Trim(request.AreaNo);

            var db = OpenDb();
            var duplicates = db.Query<ConsumeDishDup>(@"
    SELECT ISNULL(Area_No, '') AS areaNo, Ware_Week AS weekNo, ISNULL(Repast_No, '') AS repastNo, Ware_ID AS wareId,
           COUNT(1) AS cnt, MIN(ID_KEY) AS keepKey
      FROM dbo.XF_WareInWeek
     WHERE ISNULL(Repast_No, '') <> ''" + (area == null ? string.Empty : " AND ISNULL(Area_No, '') = @area") + @"
     GROUP BY ISNULL(Area_No, ''), Ware_Week, ISNULL(Repast_No, ''), Ware_ID
    HAVING COUNT(1) > 1", area == null ? Array.Empty<SqlParameter>() : new[] { SqlSession.P("@area", area) });

            if (duplicates.Count == 0) return BsApi.Ok(new { removed = 0, groups = 0, message = "没有发现重复排布" });

            db.Begin();
            try
            {
                var removed = 0;
                foreach (var duplicate in duplicates)
                {
                    removed += db.Exec(@"
    DELETE FROM dbo.XF_WareInWeek
     WHERE ISNULL(Area_No, '') = @area AND Ware_Week = @week AND ISNULL(Repast_No, '') = @repast
       AND Ware_ID = @ware AND ID_KEY <> @keep",
                        SqlSession.P("@area", duplicate.areaNo),
                        SqlSession.P("@week", duplicate.weekNo),
                        SqlSession.P("@repast", duplicate.repastNo),
                        SqlSession.P("@ware", duplicate.wareId),
                        SqlSession.P("@keep", duplicate.keepKey));
                }

                ConsumeLog.WriteSummary(db, "XF_WareInWeek", area ?? "all", "UPDATE",
                    $"去重：{duplicates.Count} 组、移除 {removed} 条（每组保留最早一条）", CurrentUser, ClientIp);
                db.Commit();

                BsAudit.Log("consume-dish", "dedupe", "wareinweek", area ?? "all", null, new { removed });
                return BsApi.Ok(new { removed, groups = duplicates.Count });
            }
            catch
            {
                db.Rollback();
                throw;
            }
        }

        private static List<ConsumeDishRow> LoadRows(SqlSession db, string area, int weekNo, out int disabledCount)
        {
            var rows = db.Query<ConsumeDishRow>(@"
    SELECT w.ID_KEY AS idKey, ISNULL(w.Area_No, '') AS areaNo, w.Ware_Week AS weekNo,
           ISNULL(w.Repast_No, '') AS repastNo, w.Ware_ID AS wareId, w.Remark AS remark,
           i.Ware_No AS wareNo, i.Ware_Name AS wareName, i.Ware_Price AS price,
           ISNULL(i.BS_Is_Enable, 1) AS enabled,
           (SELECT COUNT(1) FROM dbo.XF_WareInWeek d
             WHERE ISNULL(d.Area_No, '') = ISNULL(w.Area_No, '') AND d.Ware_Week = w.Ware_Week
               AND ISNULL(d.Repast_No, '') = ISNULL(w.Repast_No, '') AND d.Ware_ID = w.Ware_ID) AS dupCount
      FROM dbo.XF_WareInWeek w
      LEFT JOIN dbo.XF_WareInfo i ON i.Ware_ID = w.Ware_ID AND i.System_No = 'SF'
     WHERE ISNULL(w.Area_No, '') = @area AND w.Ware_Week = @week
     ORDER BY ISNULL(w.Repast_No, ''), w.Ware_ID",
                SqlSession.P("@area", area), SqlSession.P("@week", weekNo));

            foreach (var row in rows) row.duplicated = row.dupCount > 1;
            disabledCount = rows.Count(row => !row.enabled);
            return rows;
        }

        private static DateTime? ParseDate(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var result) ? (DateTime?)result : null;
        }
    }

    public class ConsumeDishRow
    {
        public int idKey { get; set; }
        public string areaNo { get; set; }
        public int weekNo { get; set; }
        public string repastNo { get; set; }
        public int wareId { get; set; }
        public string wareNo { get; set; }
        public string wareName { get; set; }
        public decimal price { get; set; }
        public bool enabled { get; set; }
        public bool duplicated { get; set; }
        public int dupCount { get; set; }
        public string remark { get; set; }
    }

    public class ConsumeDishDup
    {
        public string areaNo { get; set; }
        public int weekNo { get; set; }
        public string repastNo { get; set; }
        public int wareId { get; set; }
        public int cnt { get; set; }
        public int keepKey { get; set; }
    }

    public class ConsumeDishCellRequest
    {
        public string AreaNo { get; set; }
        public int WeekNo { get; set; }
        public string RepastNo { get; set; }
        public string Date { get; set; }
        public List<int> WareIds { get; set; }
    }

    public class ConsumeDishCopyRequest
    {
        public string FromAreaNo { get; set; }
        public int FromWeekNo { get; set; }
        public string FromRepastNo { get; set; }
        public string ToAreaNo { get; set; }
        public int ToWeekNo { get; set; }
        public string ToRepastNo { get; set; }
        public string Date { get; set; }
        public bool Overwrite { get; set; }
    }

    public class ConsumeDishDedupeRequest
    {
        public string AreaNo { get; set; }
        public bool Confirm { get; set; }
    }
}
