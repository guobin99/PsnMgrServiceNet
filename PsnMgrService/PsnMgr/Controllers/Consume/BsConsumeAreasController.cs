using PsnMgr.Bs;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Data;
using System.Linq;
using System.Net.Http;
using System.Net;
using System.Web.Http;
using System;

namespace PsnMgr.Controllers.Consume
{
    /// <summary>
    /// 区域/食堂（场所）设置：XF_Section 与 XF_Area 两级地域结构。
    /// 编号规则完全沿用 CS（区域取全表最大值补零 4 位；场所调用 XF_pd_GetMaxAreaNo），
    /// 新增仅在 BS_ 列上表达启停与排序，CS 端读取不受影响。
    /// </summary>
    [RoutePrefix("api/consume")]
    public class BsConsumeAreasController : BsConsumeControllerBase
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

        private const string AreaLabel = "食堂";

        /* ---------------- 区域 ---------------- */

        /// <summary>GET api/consume/sections：区域列表，含食堂数与启用数。</summary>
        [HttpGet]
        [Route("sections")]
        [BsRequire("consume:area:view")]
        public IHttpActionResult Sections(string keyword = null, bool? enabled = null,
            int page = 1, int pageSize = 200)
        {
            page = ConsumeRules.ClampPage(page);
            pageSize = ConsumeRules.ClampPageSize(pageSize, 200);

            var db = OpenDb();
            var where = " WHERE 1 = 1";
            var parameters = new List<SqlParameter>();
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                where += " AND (s.Sect_No LIKE @key OR s.Sect_Name LIKE @key)";
                parameters.Add(SqlSession.P("@key", "%" + ConsumeRules.Trim(keyword) + "%"));
            }
            if (enabled.HasValue)
            {
                where += " AND ISNULL(s.BS_Is_Enable, 1) = @enabled";
                parameters.Add(SqlSession.P("@enabled", enabled.Value ? 1 : 0));
            }

            var items = db.Query<ConsumeSectionRow>(@"
    SELECT s.Sect_No AS sectNo, s.Sect_Name AS sectName, s.Remark AS remark,
           ISNULL(s.BS_Is_Enable, 1) AS enabled, ISNULL(s.BS_Sort_No, 0) AS sortNo,
           (SELECT COUNT(1) FROM dbo.XF_Area a WHERE a.Sect_No = s.Sect_No) AS areaCount,
           (SELECT COUNT(1) FROM dbo.XF_Area a WHERE a.Sect_No = s.Sect_No AND ISNULL(a.BS_Is_Enable, 1) = 1) AS enabledAreaCount
      FROM dbo.XF_Section s" + where + @"
     ORDER BY ISNULL(s.BS_Sort_No, 0), s.Sect_No", parameters.ToArray());

            return BsApi.Ok(new
            {
                total = items.Count,
                items = items.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
                areaLabel = AreaLabel,
            });
        }

        /// <summary>POST api/consume/sections：新增区域，编号在事务内锁定发号。</summary>
        [HttpPost]
        [Route("sections")]
        [BsRequire("consume:area:create")]
        public IHttpActionResult CreateSection(ConsumeSectionRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var name = ConsumeRules.TrimName(request.SectName);
            if (name.Length == 0) return BsApi.BadRequest("区域名称不能为空");
            if (ConsumeRules.DbLen(name) > 20) return BsApi.BadRequest("区域名称过长：CS 的 varchar(20) 按字节计长，中文占 2 字节，请缩短后重试");

            var db = OpenDb();
            db.Begin();
            try
            {
                var duplicated = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.XF_Section WHERE REPLACE(RTRIM(LTRIM(Sect_Name)), N' ', N'') = @name",
                    SqlSession.P("@name", name.Replace(" ", string.Empty)));
                if (duplicated > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40402", $"区域名称“{name}”已存在，请换一个名称");
                }

                var next = db.ScalarInt(
                    "SELECT ISNULL(MAX(CAST(Sect_No AS INT)), 0) + 1 FROM dbo.XF_Section WITH (UPDLOCK, HOLDLOCK)");
                if (next > 9999)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40406", "区域编号已用尽（上限 9999）");
                }
                var sectNo = next.ToString("0000");

                db.Exec(@"INSERT INTO dbo.XF_Section (Sect_No, Sect_Name, Remark, BS_Is_Enable, BS_Sort_No)
    VALUES (@no, @name, @remark, @enabled, @sort)",
                    SqlSession.P("@no", sectNo),
                    SqlSession.P("@name", name),
                    SqlSession.P("@remark", ConsumeRules.CutDb(request.Remark, 20)),
                    SqlSession.P("@enabled", request.Enabled == false ? 0 : 1),
                    SqlSession.P("@sort", request.SortNo ?? 0));

                ConsumeLog.Write(db, "XF_Section", sectNo, "CREATE", null, null,
                    $"新增区域 {sectNo} {name}", CurrentUser, ClientIp);
                db.Commit();
                return BsApi.Ok(new { sectNo, sectName = name });
            }
            catch
            {
                db.Rollback();
                throw;
            }
        }

        /// <summary>PUT api/consume/sections/{sectNo}：修改名称、备注与排序。</summary>
        [HttpPut]
        [Route("sections/{sectNo}")]
        [BsRequire("consume:area:update")]
        public IHttpActionResult UpdateSection(string sectNo, ConsumeSectionRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var no = ConsumeRules.Trim(sectNo);
            var name = ConsumeRules.TrimName(request.SectName);
            if (name.Length == 0) return BsApi.BadRequest("区域名称不能为空");
            if (ConsumeRules.DbLen(name) > 20) return BsApi.BadRequest("区域名称过长：CS 的 varchar(20) 按字节计长，中文占 2 字节，请缩短后重试");

            var db = OpenDb();
            var current = db.QuerySingle<ConsumeSectionRow>(
                "SELECT Sect_No AS sectNo, Sect_Name AS sectName, Remark AS remark, ISNULL(BS_Is_Enable, 1) AS enabled, ISNULL(BS_Sort_No, 0) AS sortNo FROM dbo.XF_Section WHERE Sect_No = @no",
                SqlSession.P("@no", no));
            if (current == null) return BsApi.Fail((HttpStatusCode)404, "40404", "区域不存在，可能已被他人删除");

            db.Begin();
            try
            {
                var duplicated = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.XF_Section WHERE Sect_No <> @no AND REPLACE(RTRIM(LTRIM(Sect_Name)), N' ', N'') = @name",
                    SqlSession.P("@no", no), SqlSession.P("@name", name.Replace(" ", string.Empty)));
                if (duplicated > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40402", $"区域名称“{name}”已存在，请换一个名称");
                }

                db.Exec("UPDATE dbo.XF_Section SET Sect_Name = @name, Remark = @remark, BS_Sort_No = @sort WHERE Sect_No = @no",
                    SqlSession.P("@name", name),
                    SqlSession.P("@remark", ConsumeRules.CutDb(request.Remark, 20)),
                    SqlSession.P("@sort", request.SortNo ?? current.sortNo),
                    SqlSession.P("@no", no));

                if (!string.Equals(current.sectName, name, StringComparison.Ordinal))
                    ConsumeLog.Write(db, "XF_Section", no, "UPDATE", "Sect_Name", current.sectName, name, CurrentUser, ClientIp);
                if (!string.Equals(ConsumeRules.Trim(current.remark), ConsumeRules.Trim(request.Remark), StringComparison.Ordinal))
                    ConsumeLog.Write(db, "XF_Section", no, "UPDATE", "Remark", current.remark, request.Remark, CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-area", "update", "section", no, current, new { name });
            return BsApi.Ok(new { sectNo = no, sectName = name });
        }

        /// <summary>PATCH api/consume/sections/{sectNo}/status：启用或停用区域。</summary>
        [HttpPatch]
        [Route("sections/{sectNo}/status")]
        [BsRequire("consume:area:update")]
        public IHttpActionResult SetSectionStatus(string sectNo, ConsumeStatusRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var no = ConsumeRules.Trim(sectNo);
            var db = OpenDb();
            var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_Section WHERE Sect_No = @no", SqlSession.P("@no", no)) > 0;
            if (!exists) return BsApi.Fail((HttpStatusCode)404, "40404", "区域不存在，可能已被他人删除");

            // V408：区域下仍有启用的食堂（场所）时不允许停用
            if (!request.Enabled)
            {
                var enabledAreas = db.Query<ConsumeCodeRow>(
                    "SELECT Area_No AS code, Area_Name AS name FROM dbo.XF_Area WHERE Sect_No = @no AND ISNULL(BS_Is_Enable, 1) = 1 ORDER BY Area_No",
                    SqlSession.P("@no", no));
                if (enabledAreas.Count > 0 && !request.Force)
                {
                    var list = string.Join("、", enabledAreas.Take(10).Select(r => (r.code ?? string.Empty) + " " + (r.name ?? string.Empty)));
                    return BsApi.Fail((HttpStatusCode)409, "40406",
                        $"该区域下仍有 {enabledAreas.Count} 个启用的{AreaLabel}（{list}），请先停用它们再停用区域");
                }
            }

            db.Begin();
            try
            {
                db.Exec("UPDATE dbo.XF_Section SET BS_Is_Enable = @enabled WHERE Sect_No = @no",
                    SqlSession.P("@enabled", request.Enabled ? 1 : 0), SqlSession.P("@no", no));
                ConsumeLog.Write(db, "XF_Section", no, "STATUS", "BS_Is_Enable",
                    request.Enabled ? "0" : "1", request.Enabled ? "1" : "0", CurrentUser, ClientIp, request.Reason);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-area", request.Enabled ? "enable" : "disable", "section", no, null, null);
            return BsApi.Ok(new { sectNo = no, enabled = request.Enabled });
        }

        /// <summary>DELETE api/consume/sections/{sectNo}：删除区域，被食堂引用时拒绝。</summary>
        [HttpDelete]
        [Route("sections/{sectNo}")]
        [BsRequire("consume:area:delete")]
        public IHttpActionResult DeleteSection(string sectNo)
        {
            var no = ConsumeRules.Trim(sectNo);
            var db = OpenDb();
            db.Begin();
            try
            {
                var current = db.QuerySingle<ConsumeSectionRow>(
                    "SELECT Sect_No AS sectNo, Sect_Name AS sectName FROM dbo.XF_Section WITH (UPDLOCK) WHERE Sect_No = @no",
                    SqlSession.P("@no", no));
                if (current == null)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)404, "40404", "区域不存在，可能已被他人删除");
                }

                var refs = ConsumeRef.SectionAreas(db, no);
                if (refs.Count > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)409, "40403",
                        $"该区域被 {refs.Count} 个{AreaLabel}引用（{string.Join("、", refs.Take(10))}），不能删除；如需下线请改为停用");
                }

                db.Exec("DELETE FROM dbo.XF_Section WHERE Sect_No = @no", SqlSession.P("@no", no));
                ConsumeLog.Write(db, "XF_Section", no, "DELETE", null, current.sectName, null, CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-area", "delete", "section", no, null, null);
            return BsApi.Ok(new { sectNo = no });
        }

        /* ---------------- 食堂（场所） ---------------- */

        /// <summary>GET api/consume/areas：食堂（场所）列表，支持区域、关键字与状态筛选。</summary>
        [HttpGet]
        [Route("areas")]
        [BsRequire("consume:area:view")]
        public IHttpActionResult Areas(string sectNo = null, string keyword = null, bool? enabled = null,
            int page = 1, int pageSize = 50)
        {
            page = ConsumeRules.ClampPage(page);
            pageSize = ConsumeRules.ClampPageSize(pageSize, 50);

            var db = OpenDb();
            var where = " WHERE 1 = 1";
            var parameters = new List<SqlParameter>();
            if (!string.IsNullOrWhiteSpace(sectNo))
            {
                where += " AND a.Sect_No = @sect";
                parameters.Add(SqlSession.P("@sect", ConsumeRules.Trim(sectNo)));
            }
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                where += " AND (a.Area_No LIKE @key OR a.Area_Name LIKE @key OR a.BS_Manager LIKE @key)";
                parameters.Add(SqlSession.P("@key", "%" + ConsumeRules.Trim(keyword) + "%"));
            }
            if (enabled.HasValue)
            {
                where += " AND ISNULL(a.BS_Is_Enable, 1) = @enabled";
                parameters.Add(SqlSession.P("@enabled", enabled.Value ? 1 : 0));
            }

            var items = db.Query<ConsumeAreaRow>(@"
    SELECT a.Area_No AS areaNo, a.Area_Name AS areaName, a.Sect_No AS sectNo, s.Sect_Name AS sectName,
           a.Remark AS remark, ISNULL(a.BS_Manager, '') AS manager, ISNULL(a.BS_Tel, '') AS tel,
           ISNULL(a.BS_Is_Enable, 1) AS enabled, ISNULL(a.BS_Sort_No, 0) AS sortNo,
           x.Cost_Center AS costCenter, x.Update_Time AS updateTime,
           (SELECT COUNT(1) FROM dbo.ST_MOC m WHERE m.Area_No = a.Area_No AND m.System_No = 'SF') AS mocCount
      FROM dbo.XF_Area a
      LEFT JOIN dbo.XF_Section s ON s.Sect_No = a.Sect_No
      LEFT JOIN dbo.BS_AreaExt x ON x.Area_No = a.Area_No AND x.Level_Flag = 2" + where + @"
     ORDER BY ISNULL(a.BS_Sort_No, 0), a.Area_No", parameters.ToArray());

            return BsApi.Ok(new
            {
                total = items.Count,
                items = items.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
                areaLabel = AreaLabel,
            });
        }

        /// <summary>GET api/consume/areas/tree：区域与食堂两级树，供各页下拉使用。</summary>
        [HttpGet]
        [Route("areas/tree")]
        [BsRequire("consume:area:view")]
        public IHttpActionResult AreaTree(bool onlyEnabled = true, string systemNo = "SF")
        {
            var db = OpenDb();
            var filter = onlyEnabled ? " AND ISNULL(a.BS_Is_Enable, 1) = 1" : string.Empty;
            var areas = db.Query<ConsumeAreaRow>($@"
    SELECT a.Area_No AS areaNo, a.Area_Name AS areaName, a.Sect_No AS sectNo, s.Sect_Name AS sectName,
           ISNULL(a.BS_Sort_No, 0) AS sortNo
      FROM dbo.XF_Area a
      LEFT JOIN dbo.XF_Section s ON s.Sect_No = a.Sect_No
     WHERE SUBSTRING(a.Area_No, 1, 2) = @sys{filter}
     ORDER BY ISNULL(a.BS_Sort_No, 0), a.Area_No", SqlSession.P("@sys", ConsumeRules.Trim(systemNo)));

            var sections = db.Query<ConsumeSectionRow>(@"
    SELECT s.Sect_No AS sectNo, s.Sect_Name AS sectName, ISNULL(s.BS_Sort_No, 0) AS sortNo
      FROM dbo.XF_Section s
     ORDER BY ISNULL(s.BS_Sort_No, 0), s.Sect_No");

            var nodes = sections.Select(section => new
            {
                value = section.sectNo,
                title = section.sectName,
                selectable = false,
                children = areas.Where(a => string.Equals(a.sectNo, section.sectNo, StringComparison.Ordinal))
                    .Select(a => new { value = a.areaNo, title = a.areaName, selectable = true })
                    .ToList(),
            }).ToList();

            return BsApi.Ok(new
            {
                nodes,
                areas = areas.Select(a => new { areaNo = a.areaNo, areaName = a.areaName, sectNo = a.sectNo, sectName = a.sectName }),
                areaLabel = AreaLabel,
            });
        }

        /// <summary>GET api/consume/areas/options：食堂下拉（不分页，供终端/每日菜品/消费模式页）。</summary>
        [HttpGet]
        [Route("areas/options")]
        [BsRequire("consume:area:view", "consume:terminal:view", "consume:dailyDish:view", "consume:mode:view")]
        public IHttpActionResult AreaOptions(string systemNo = "SF", bool onlyEnabled = true)
        {
            var db = OpenDb();
            var filter = onlyEnabled ? " AND ISNULL(BS_Is_Enable, 1) = 1" : string.Empty;
            var items = db.Query<ConsumeAreaRow>($@"
    SELECT Area_No AS areaNo, Area_Name AS areaName, Sect_No AS sectNo, ISNULL(BS_Sort_No, 0) AS sortNo
      FROM dbo.XF_Area WHERE SUBSTRING(Area_No, 1, 2) = @sys{filter}
     ORDER BY ISNULL(BS_Sort_No, 0), Area_No", SqlSession.P("@sys", ConsumeRules.Trim(systemNo)));
            return BsApi.Ok(new { items, areaLabel = AreaLabel });
        }

        /// <summary>GET api/consume/areas/{areaNo}/references：引用明细，供删除前置提示。</summary>
        [HttpGet]
        [Route("areas/{areaNo}/references")]
        [BsRequire("consume:area:view")]
        public IHttpActionResult AreaReferences(string areaNo = null)
        {
            var db = OpenDb();
            var no = ConsumeRules.Trim(areaNo);
            var mocs = ConsumeRef.AreaMocs(db, no);
            return BsApi.Ok(new
            {
                areaNo = no,
                deletable = mocs.Count == 0,
                mocCount = mocs.Count,
                mocs,
                message = mocs.Count == 0 ? null : $"该{AreaLabel}被 {mocs.Count} 台终端引用：{string.Join("、", mocs.Take(10))}",
            });
        }

        /// <summary>POST api/consume/areas：新增食堂（场所），编号调用 CS 的 XF_pd_GetMaxAreaNo。</summary>
        [HttpPost]
        [Route("areas")]
        [BsRequire("consume:area:create")]
        public IHttpActionResult CreateArea(ConsumeAreaRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var name = ConsumeRules.TrimName(request.AreaName);
            if (name.Length == 0) return BsApi.BadRequest($"{AreaLabel}名称不能为空");
            if (ConsumeRules.DbLen(name) > 30) return BsApi.BadRequest($"{AreaLabel}名称过长：CS 的 varchar(30) 按字节计长，中文占 2 字节，请缩短后重试");

            var sectNo = ConsumeRules.Trim(request.SectNo);
            if (sectNo.Length == 0) return BsApi.BadRequest($"请先选择所属区域");

            var db = OpenDb();
            var sectionExists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_Section WHERE Sect_No = @no", SqlSession.P("@no", sectNo)) > 0;
            if (!sectionExists) return BsApi.BadRequest($"区域 {sectNo} 不存在，请刷新后重试");

            db.Begin();
            try
            {
                var duplicated = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.XF_Area WHERE Sect_No = @sect AND REPLACE(RTRIM(LTRIM(Area_Name)), N' ', N'') = @name",
                    SqlSession.P("@sect", sectNo), SqlSession.P("@name", name.Replace(" ", string.Empty)));
                if (duplicated > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40402", $"该区域下已存在名为“{name}”的{AreaLabel}，请换一个名称");
                }

                var areaNo = NextAreaNo(db, ConsumeRules.Trim(request.ParentAreaNo));
                if (areaNo.Length == 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40401", "层级过深：场所编号已达 12 位上限，不能再增加下级场所");
                }
                if (areaNo.Length > 12)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40401", "层级过深：场所编号已达 12 位上限，不能再增加下级场所");
                }

                db.Exec(@"INSERT INTO dbo.XF_Area (Area_No, Sect_No, Area_Name, Remark, BS_Is_Enable, BS_Sort_No, BS_Manager, BS_Tel)
    VALUES (@no, @sect, @name, @remark, @enabled, @sort, @manager, @tel)",
                    SqlSession.P("@no", areaNo),
                    SqlSession.P("@sect", sectNo),
                    SqlSession.P("@name", name),
                    SqlSession.P("@remark", ConsumeRules.CutDb(request.Remark, 20)),
                    SqlSession.P("@enabled", request.Enabled == false ? 0 : 1),
                    SqlSession.P("@sort", request.SortNo ?? 0),
                    SqlSession.P("@manager", ConsumeRules.CutDb(request.Manager, 20)),
                    SqlSession.P("@tel", ConsumeRules.CutDb(request.Tel, 35)));

                db.Exec(@"IF NOT EXISTS (SELECT 1 FROM dbo.BS_AreaExt WHERE Area_No = @no)
    INSERT INTO dbo.BS_AreaExt (Area_No, Level_Flag, Cost_Center, Update_User, Update_Time)
    VALUES (@no, 2, @cost, @user, GETDATE())",
                    SqlSession.P("@no", areaNo),
                    SqlSession.P("@cost", ConsumeRules.CutDb(request.CostCenter, 20)),
                    SqlSession.P("@user", ConsumeRules.CutDb(CurrentUser, 20)));

                ConsumeLog.Write(db, "XF_Area", areaNo, "CREATE", null, null,
                    $"新增{AreaLabel} {areaNo} {name}（区域 {sectNo}）", CurrentUser, ClientIp);
                db.Commit();
                return BsApi.Ok(new { areaNo, areaName = name, sectNo });
            }
            catch
            {
                db.Rollback();
                throw;
            }
        }

        /// <summary>PUT api/consume/areas/{areaNo}：修改名称、负责人、电话、备注与排序；编号不可改。</summary>
        [HttpPut]
        [Route("areas/{areaNo}")]
        [BsRequire("consume:area:update")]
        public IHttpActionResult UpdateArea(string areaNo, ConsumeAreaRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var no = ConsumeRules.Trim(areaNo);
            var name = ConsumeRules.TrimName(request.AreaName);
            if (name.Length == 0) return BsApi.BadRequest($"{AreaLabel}名称不能为空");
            if (ConsumeRules.DbLen(name) > 30) return BsApi.BadRequest($"{AreaLabel}名称过长：CS 的 varchar(30) 按字节计长，中文占 2 字节，请缩短后重试");

            var db = OpenDb();
            var current = db.QuerySingle<ConsumeAreaRow>(
                "SELECT Area_No AS areaNo, Area_Name AS areaName, Sect_No AS sectNo, Remark AS remark, ISNULL(BS_Manager,'') AS manager, ISNULL(BS_Tel,'') AS tel, ISNULL(BS_Sort_No,0) AS sortNo FROM dbo.XF_Area WHERE Area_No = @no",
                SqlSession.P("@no", no));
            if (current == null) return BsApi.Fail((HttpStatusCode)404, "40404", $"{AreaLabel}不存在，可能已被他人删除");

            db.Begin();
            try
            {
                var duplicated = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.XF_Area WHERE Area_No <> @no AND Sect_No = @sect AND REPLACE(RTRIM(LTRIM(Area_Name)), N' ', N'') = @name",
                    SqlSession.P("@no", no), SqlSession.P("@sect", current.sectNo), SqlSession.P("@name", name.Replace(" ", string.Empty)));
                if (duplicated > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40402", $"该区域下已存在名为“{name}”的{AreaLabel}，请换一个名称");
                }

                db.Exec(@"UPDATE dbo.XF_Area SET Area_Name = @name, Remark = @remark, BS_Sort_No = @sort, BS_Manager = @manager, BS_Tel = @tel
     WHERE Area_No = @no",
                    SqlSession.P("@name", name),
                    SqlSession.P("@remark", ConsumeRules.CutDb(request.Remark, 20)),
                    SqlSession.P("@sort", request.SortNo ?? current.sortNo),
                    SqlSession.P("@manager", ConsumeRules.CutDb(request.Manager, 20)),
                    SqlSession.P("@tel", ConsumeRules.CutDb(request.Tel, 35)),
                    SqlSession.P("@no", no));

                db.Exec(@"IF EXISTS (SELECT 1 FROM dbo.BS_AreaExt WHERE Area_No = @no)
        UPDATE dbo.BS_AreaExt SET Cost_Center = @cost, Update_User = @user, Update_Time = GETDATE() WHERE Area_No = @no
    ELSE
        INSERT INTO dbo.BS_AreaExt (Area_No, Level_Flag, Cost_Center, Update_User, Update_Time)
        VALUES (@no, 2, @cost, @user, GETDATE())",
                    SqlSession.P("@no", no),
                    SqlSession.P("@cost", ConsumeRules.CutDb(request.CostCenter, 20)),
                    SqlSession.P("@user", ConsumeRules.CutDb(CurrentUser, 20)));

                if (!string.Equals(current.areaName, name, StringComparison.Ordinal))
                    ConsumeLog.Write(db, "XF_Area", no, "UPDATE", "Area_Name", current.areaName, name, CurrentUser, ClientIp);
                if (!string.Equals(ConsumeRules.Trim(current.manager), ConsumeRules.Trim(request.Manager), StringComparison.Ordinal))
                    ConsumeLog.Write(db, "XF_Area", no, "UPDATE", "BS_Manager", current.manager, request.Manager, CurrentUser, ClientIp);
                if (!string.Equals(ConsumeRules.Trim(current.tel), ConsumeRules.Trim(request.Tel), StringComparison.Ordinal))
                    ConsumeLog.Write(db, "XF_Area", no, "UPDATE", "BS_Tel", current.tel, request.Tel, CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-area", "update", "area", no, current, new { name });
            return BsApi.Ok(new { areaNo = no, areaName = name });
        }

        /// <summary>PATCH api/consume/areas/{areaNo}/status：启用或停用食堂（场所）。</summary>
        [HttpPatch]
        [Route("areas/{areaNo}/status")]
        [BsRequire("consume:area:update")]
        public IHttpActionResult SetAreaStatus(string areaNo, ConsumeStatusRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var no = ConsumeRules.Trim(areaNo);

            var db = OpenDb();
            var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_Area WHERE Area_No = @no", SqlSession.P("@no", no)) > 0;
            if (!exists) return BsApi.Fail((HttpStatusCode)404, "40404", $"{AreaLabel}不存在，可能已被他人删除");

            // V411：停用前提示其下终端，确认（force）后放行
            if (!request.Enabled)
            {
                var mocs = ConsumeRef.AreaMocs(db, no);
                if (mocs.Count > 0 && !request.Force)
                {
                    return BsApi.Fail((HttpStatusCode)409, "40406",
                        $"停用后 {mocs.Count} 台终端将不可再选择该{AreaLabel}（{string.Join("、", mocs.Take(10))}），确认停用请再次提交");
                }
            }

            db.Begin();
            try
            {
                db.Exec("UPDATE dbo.XF_Area SET BS_Is_Enable = @enabled WHERE Area_No = @no",
                    SqlSession.P("@enabled", request.Enabled ? 1 : 0), SqlSession.P("@no", no));
                ConsumeLog.Write(db, "XF_Area", no, "STATUS", "BS_Is_Enable",
                    request.Enabled ? "0" : "1", request.Enabled ? "1" : "0", CurrentUser, ClientIp, request.Reason);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-area", request.Enabled ? "enable" : "disable", "area", no, null, null);
            return BsApi.Ok(new { areaNo = no, enabled = request.Enabled });
        }

        /// <summary>DELETE api/consume/areas/{areaNo}：删除食堂（场所），被终端引用时拒绝。</summary>
        [HttpDelete]
        [Route("areas/{areaNo}")]
        [BsRequire("consume:area:delete")]
        public IHttpActionResult DeleteArea(string areaNo)
        {
            var no = ConsumeRules.Trim(areaNo);
            var db = OpenDb();
            db.Begin();
            try
            {
                var current = db.QuerySingle<ConsumeAreaRow>(
                    "SELECT Area_No AS areaNo, Area_Name AS areaName FROM dbo.XF_Area WITH (UPDLOCK) WHERE Area_No = @no",
                    SqlSession.P("@no", no));
                if (current == null)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)404, "40404", $"{AreaLabel}不存在，可能已被他人删除");
                }

                var mocs = ConsumeRef.AreaMocs(db, no);
                if (mocs.Count > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)409, "40403",
                        $"该{AreaLabel}被 {mocs.Count} 台终端引用（{string.Join("、", mocs.Take(10))}），不能删除；如需下线请改为停用");
                }

                db.Exec("DELETE FROM dbo.BS_AreaExt WHERE Area_No = @no", SqlSession.P("@no", no));
                db.Exec("DELETE FROM dbo.XF_Area WHERE Area_No = @no", SqlSession.P("@no", no));
                ConsumeLog.Write(db, "XF_Area", no, "DELETE", null, current.areaName, null, CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-area", "delete", "area", no, null, null);
            return BsApi.Ok(new { areaNo = no });
        }

        /// <summary>
        /// 场所编号发号：优先调用 CS 的 XF_pd_GetMaxAreaNo（层级段码与 CS 完全一致），
        /// 过程缺失时按同一规则在应用层计算，避免不同库版本行为分叉。
        /// </summary>
        private static string NextAreaNo(SqlSession db, string parentAreaNo)
        {
            const string systemNo = "SF";
            try
            {
                var value = db.Scalar("EXEC dbo.XF_pd_GetMaxAreaNo @area, @sys",
                    SqlSession.P("@area", parentAreaNo), SqlSession.P("@sys", systemNo)) as string;
                if (!string.IsNullOrWhiteSpace(value)) return ConsumeRules.Trim(value);
            }
            catch
            {
                // 过程不存在或被禁用时走下面的兜底计算
            }

            if (parentAreaNo.Length == 0)
            {
                var max = db.Scalar("SELECT MAX(Area_No) FROM dbo.XF_Area WHERE LEN(Area_No) = 4 AND SUBSTRING(Area_No, 1, 2) = @sys",
                    SqlSession.P("@sys", systemNo)) as string;
                var index = 1;
                if (!string.IsNullOrWhiteSpace(max) && max.Length == 4 && int.TryParse(max.Substring(2, 2), out var current)) index = current + 1;
                if (index >= 99) return string.Empty;
                return systemNo + index.ToString("00");
            }

            var siblingMax = db.Scalar(
                "SELECT MAX(Area_No) FROM dbo.XF_Area WHERE Area_No LIKE @like AND LEN(Area_No) = @len AND SUBSTRING(Area_No, 1, 2) = @sys",
                SqlSession.P("@like", parentAreaNo + "%"),
                SqlSession.P("@len", parentAreaNo.Length + 2),
                SqlSession.P("@sys", systemNo)) as string;
            var next = 1;
            if (!string.IsNullOrWhiteSpace(siblingMax) && siblingMax.Length == parentAreaNo.Length + 2
                && int.TryParse(siblingMax.Substring(parentAreaNo.Length, 2), out var tail)) next = tail + 1;
            if (next >= 99) return string.Empty;
            return parentAreaNo + next.ToString("00");
        }
    }

    public class ConsumeSectionRow
    {
        public string sectNo { get; set; }
        public string sectName { get; set; }
        public string remark { get; set; }
        public bool enabled { get; set; }
        public int sortNo { get; set; }
        public int areaCount { get; set; }
        public int enabledAreaCount { get; set; }
    }

    public class ConsumeAreaRow
    {
        public string areaNo { get; set; }
        public string areaName { get; set; }
        public string sectNo { get; set; }
        public string sectName { get; set; }
        public string remark { get; set; }
        public string manager { get; set; }
        public string tel { get; set; }
        public bool enabled { get; set; }
        public int sortNo { get; set; }
        public string costCenter { get; set; }
        public DateTime? updateTime { get; set; }
        public int mocCount { get; set; }
    }

    public class ConsumeSectionRequest
    {
        public string SectName { get; set; }
        public string Remark { get; set; }
        public int? SortNo { get; set; }
        public bool? Enabled { get; set; }
    }

    public class ConsumeAreaRequest
    {
        public string AreaName { get; set; }
        public string SectNo { get; set; }
        public string ParentAreaNo { get; set; }
        public string Remark { get; set; }
        public string Manager { get; set; }
        public string Tel { get; set; }
        public string CostCenter { get; set; }
        public int? SortNo { get; set; }
        public bool? Enabled { get; set; }
    }

    public class ConsumeStatusRequest
    {
        public bool Enabled { get; set; }
        public bool Force { get; set; }
        public string Reason { get; set; }
    }
}
