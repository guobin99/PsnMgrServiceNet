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
    /// 菜谱类别与商品类别：同一张 XF_WareType，用 usage 参数区分用途（menu = 菜谱，goods = 商品）。
    /// 用途判定采用两级策略（文档 6.2.1）：先看 Type_Mode（1 菜谱 / 0 商品），
    /// 若现场 Type_Mode 全为 0 或取值不规则，退化为“被哪个子系统的菜品引用过”。
    /// 这样在口径未确认前不会出现“类别不见了”。
    /// </summary>
    [RoutePrefix("api/consume/ware-types")]
    public class BsConsumeWareTypesController : BsConsumeControllerBase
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

        /// <summary>usage 到子系统与权限前缀的映射，菜单与商品共用同一套端点。</summary>
        private static bool IsMenu(string usage) => !string.Equals(ConsumeRules.Trim(usage), "goods", StringComparison.OrdinalIgnoreCase);
        private static string SystemNo(string usage) => IsMenu(usage) ? "SF" : "XF";
        private static string Prefix(string usage) => IsMenu(usage) ? "consume:menu" : "consume:ware";

        /// <summary>GET api/consume/ware-types?usage=menu：类别列表，含引用数。</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("consume:menu:view", "consume:ware:view")]
        public IHttpActionResult List(string usage = null, string keyword = null, bool? enabled = null)
        {
            if (!CheckUsage(usage, "view", out var denied)) return denied;

            var db = OpenDb();
            var items = LoadTypes(db);
            var useMode = items.Any(item => item.typeMode == 1);
            var menu = IsMenu(usage);

            IEnumerable<ConsumeWareTypeRow> selected = useMode
                ? items.Where(item => menu ? item.typeMode == 1 : item.typeMode != 1)
                : items.Where(item => menu
                    ? item.sfCount > 0 || (item.sfCount == 0 && item.xfCount == 0)
                    : item.xfCount > 0 || (item.sfCount == 0 && item.xfCount == 0));

            var list = selected.ToList();
            foreach (var item in list)
            {
                item.refCount = menu ? item.sfCount : item.xfCount;
                // 类别用途与实际引用不匹配时打标记，交业务确认后修正，不自动改写
                item.modeMismatch = useMode
                    ? (menu && item.xfCount > 0 && item.sfCount == 0) || (!menu && item.sfCount > 0 && item.xfCount == 0)
                    : false;
                item.usage = menu ? "menu" : "goods";
            }

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                var key = ConsumeRules.Trim(keyword);
                list = list.Where(item =>
                        (item.typeNo ?? string.Empty).IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0
                        || (item.typeName ?? string.Empty).IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0)
                    .ToList();
            }
            if (enabled.HasValue) list = list.Where(item => item.enabled == enabled.Value).ToList();

            return BsApi.Ok(new
            {
                total = list.Count,
                items = list.OrderBy(item => item.sortNo).ThenBy(item => item.typeNo, StringComparer.Ordinal).ToList(),
                usage = menu ? "menu" : "goods",
                useTypeMode = useMode,
                hint = useMode ? null : "现场类别未按 Type_Mode 区分用途，已按“被哪个子系统的菜品引用”归类",
            });
        }

        /// <summary>GET api/consume/ware-types/options：下拉选项，两类用途一次返回。</summary>
        [HttpGet]
        [Route("options")]
        [BsRequire("consume:menu:view", "consume:ware:view", "consume:dailyDish:view")]
        public IHttpActionResult Options(bool onlyEnabled = true)
        {
            var db = OpenDb();
            var items = LoadTypes(db);
            var useMode = items.Any(item => item.typeMode == 1);

            object Build(bool menu)
            {
                var list = useMode
                    ? items.Where(item => menu ? item.typeMode == 1 : item.typeMode != 1)
                    : items.Where(item => menu
                        ? item.sfCount > 0 || (item.sfCount == 0 && item.xfCount == 0)
                        : item.xfCount > 0 || (item.sfCount == 0 && item.xfCount == 0));
                if (onlyEnabled) list = list.Where(item => item.enabled);
                return list.OrderBy(item => item.sortNo).ThenBy(item => item.typeNo, StringComparer.Ordinal)
                    .Select(item => new { typeNo = item.typeNo, typeName = item.typeName, enabled = item.enabled })
                    .ToList();
            }

            return BsApi.Ok(new { menu = Build(true), goods = Build(false) });
        }

        /// <summary>POST api/consume/ware-types：新增类别，编号走 CS 的 st_pd_GetMaxID。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("consume:menu:update", "consume:ware:update")]
        public IHttpActionResult Create(ConsumeWareTypeRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            if (!CheckUsage(request.Usage, "update", out var denied)) return denied;
            var menu = IsMenu(request.Usage);

            var name = ConsumeRules.TrimName(request.TypeName);
            if (name.Length == 0) return BsApi.BadRequest("类别名称不能为空");
            if (name.Length > 50) return BsApi.BadRequest("类别名称不得超过 50 个字符");

            var db = OpenDb();
            db.Begin();
            try
            {
                var duplicated = db.Query<ConsumeWareTypeRow>(@"
    SELECT Type_No AS typeNo, Type_Name AS typeName, Type_Mode AS typeMode,
           (SELECT COUNT(1) FROM dbo.XF_WareInfo w WHERE w.Ware_Type = t.Type_No AND w.System_No = 'SF') AS sfCount,
           (SELECT COUNT(1) FROM dbo.XF_WareInfo w WHERE w.Ware_Type = t.Type_No AND w.System_No = 'XF') AS xfCount
      FROM dbo.XF_WareType t
     WHERE REPLACE(RTRIM(LTRIM(Type_Name)), N' ', N'') = @name", SqlSession.P("@name", name.Replace(" ", string.Empty)));
                var useMode = duplicated.Count == 0 ? true : duplicated.Any(item => item.typeMode == 1);
                var conflict = duplicated.Any(item => useMode ? (menu ? item.typeMode == 1 : item.typeMode != 1) : (menu ? item.sfCount > 0 : item.xfCount > 0));
                if (conflict)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40402", $"{(menu ? "菜谱" : "商品")}类别名称“{name}”已存在，请换一个名称");
                }

                var typeNo = NextTypeNo(db);
                if (typeNo.Length == 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40406", "类别编号发号失败，请确认数据库中存在 st_pd_GetMaxID 存储过程");
                }

                db.Exec(@"INSERT INTO dbo.XF_WareType (Type_No, Type_Name, Remark, Type_Mode, BS_Is_Enable, BS_Sort_No)
    VALUES (@no, @name, @remark, @mode, @enabled, @sort)",
                    SqlSession.P("@no", typeNo),
                    SqlSession.P("@name", name),
                    SqlSession.P("@remark", ConsumeRules.Cut(request.Remark, 100)),
                    SqlSession.P("@mode", menu ? 1 : 0),
                    SqlSession.P("@enabled", request.Enabled == false ? 0 : 1),
                    SqlSession.P("@sort", request.SortNo ?? 0));

                ConsumeLog.Write(db, "XF_WareType", typeNo, "CREATE", null, null,
                    $"新增{(menu ? "菜谱" : "商品")}类别 {typeNo} {name}", CurrentUser, ClientIp);
                db.Commit();
                return BsApi.Ok(new { typeNo, typeName = name, usage = menu ? "menu" : "goods" });
            }
            catch
            {
                db.Rollback();
                throw;
            }
        }

        /// <summary>PUT api/consume/ware-types/{typeNo}：修改类别名称、备注与排序。</summary>
        [HttpPut]
        [Route("{typeNo}")]
        [BsRequire("consume:menu:update", "consume:ware:update")]
        public IHttpActionResult Update(string typeNo, ConsumeWareTypeRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            if (!CheckUsage(request.Usage, "update", out var denied)) return denied;
            var menu = IsMenu(request.Usage);
            var no = ConsumeRules.Trim(typeNo);

            var name = ConsumeRules.TrimName(request.TypeName);
            if (name.Length == 0) return BsApi.BadRequest("类别名称不能为空");
            if (name.Length > 50) return BsApi.BadRequest("类别名称不得超过 50 个字符");

            var db = OpenDb();
            var current = db.QuerySingle<ConsumeWareTypeRow>(
                "SELECT Type_No AS typeNo, Type_Name AS typeName, Remark AS remark, Type_Mode AS typeMode, ISNULL(BS_Is_Enable,1) AS enabled, ISNULL(BS_Sort_No,0) AS sortNo FROM dbo.XF_WareType WHERE Type_No = @no",
                SqlSession.P("@no", no));
            if (current == null) return BsApi.Fail((HttpStatusCode)404, "40404", "类别不存在，可能已被他人删除");

            db.Begin();
            try
            {
                var duplicated = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.XF_WareType WHERE Type_No <> @no AND Type_Mode = @mode AND REPLACE(RTRIM(LTRIM(Type_Name)), N' ', N'') = @name",
                    SqlSession.P("@no", no), SqlSession.P("@mode", current.typeMode),
                    SqlSession.P("@name", name.Replace(" ", string.Empty)));
                if (duplicated > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40402", $"类别名称“{name}”已存在，请换一个名称");
                }

                db.Exec(@"UPDATE dbo.XF_WareType SET Type_Name = @name, Remark = @remark, BS_Sort_No = @sort
     WHERE Type_No = @no",
                    SqlSession.P("@name", name),
                    SqlSession.P("@remark", ConsumeRules.Cut(request.Remark, 100)),
                    SqlSession.P("@sort", request.SortNo ?? current.sortNo),
                    SqlSession.P("@no", no));

                if (!string.Equals(current.typeName, name, StringComparison.Ordinal))
                    ConsumeLog.Write(db, "XF_WareType", no, "UPDATE", "Type_Name", current.typeName, name, CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-ware-type", "update", "waretype", no, current, new { name });
            return BsApi.Ok(new { typeNo = no, typeName = name, usage = menu ? "menu" : "goods" });
        }

        /// <summary>PATCH api/consume/ware-types/{typeNo}/status：启停类别，已归属的菜品保留原值。</summary>
        [HttpPatch]
        [Route("{typeNo}/status")]
        [BsRequire("consume:menu:update", "consume:ware:update")]
        public IHttpActionResult SetStatus(string typeNo, ConsumeStatusRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var no = ConsumeRules.Trim(typeNo);

            var db = OpenDb();
            var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_WareType WHERE Type_No = @no", SqlSession.P("@no", no)) > 0;
            if (!exists) return BsApi.Fail((HttpStatusCode)404, "40404", "类别不存在，可能已被他人删除");

            db.Begin();
            try
            {
                db.Exec("UPDATE dbo.XF_WareType SET BS_Is_Enable = @enabled WHERE Type_No = @no",
                    SqlSession.P("@enabled", request.Enabled ? 1 : 0), SqlSession.P("@no", no));
                ConsumeLog.Write(db, "XF_WareType", no, "STATUS", "BS_Is_Enable",
                    request.Enabled ? "0" : "1", request.Enabled ? "1" : "0", CurrentUser, ClientIp, request.Reason);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-ware-type", request.Enabled ? "enable" : "disable", "waretype", no, null, null);
            return BsApi.Ok(new { typeNo = no, enabled = request.Enabled });
        }

        /// <summary>DELETE api/consume/ware-types/{typeNo}：删除类别，被菜品引用时拒绝。</summary>
        [HttpDelete]
        [Route("{typeNo}")]
        [BsRequire("consume:menu:delete", "consume:ware:delete")]
        public IHttpActionResult Delete(string typeNo, string usage = null)
        {
            if (!CheckUsage(usage, "delete", out var denied)) return denied;
            var menu = IsMenu(usage);
            var no = ConsumeRules.Trim(typeNo);

            var db = OpenDb();
            db.Begin();
            try
            {
                var current = db.QuerySingle<ConsumeWareTypeRow>(
                    "SELECT Type_No AS typeNo, Type_Name AS typeName FROM dbo.XF_WareType WITH (UPDLOCK) WHERE Type_No = @no",
                    SqlSession.P("@no", no));
                if (current == null)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)404, "40404", "类别不存在，可能已被他人删除");
                }

                var refs = ConsumeRef.WareTypeRefs(db, no, SystemNo(usage));
                if (refs.Count > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)409, "40403", $"该类别被 {string.Join("、", refs)} 引用，不能删除；如需下线请改为停用");
                }

                db.Exec("DELETE FROM dbo.XF_WareType WHERE Type_No = @no", SqlSession.P("@no", no));
                ConsumeLog.Write(db, "XF_WareType", no, "DELETE", null, current.typeName, null, CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-ware-type", "delete", "waretype", no, null, null);
            return BsApi.Ok(new { typeNo = no, usage = menu ? "menu" : "goods" });
        }

        private static List<ConsumeWareTypeRow> LoadTypes(SqlSession db)
        {
            return db.Query<ConsumeWareTypeRow>(@"
    SELECT t.Type_No AS typeNo, t.Type_Name AS typeName, t.Remark AS remark, t.Type_Mode AS typeMode,
           ISNULL(t.BS_Is_Enable, 1) AS enabled, ISNULL(t.BS_Sort_No, 0) AS sortNo,
           (SELECT COUNT(1) FROM dbo.XF_WareInfo w WHERE w.Ware_Type = t.Type_No AND w.System_No = 'SF') AS sfCount,
           (SELECT COUNT(1) FROM dbo.XF_WareInfo w WHERE w.Ware_Type = t.Type_No AND w.System_No = 'XF') AS xfCount
      FROM dbo.XF_WareType t");
        }

        /// <summary>类别编号发号：优先用 st_pd_GetMaxID（CS 与 BS 共用号段），缺失时退化为数值最大值加一。</summary>
        private static string NextTypeNo(SqlSession db)
        {
            try
            {
                var value = db.Scalar("EXEC dbo.st_pd_GetMaxID @table", SqlSession.P("@table", "XF_WareType"));
                if (value != null) return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                // 过程缺失时走兜底
            }

            var next = db.ScalarInt(
                "SELECT ISNULL(MAX(CASE WHEN Type_No NOT LIKE '%[^0-9]%' AND LEN(Type_No) <= 9 THEN CAST(Type_No AS INT) END), 0) + 1 FROM dbo.XF_WareType WITH (UPDLOCK, HOLDLOCK)");
            return next.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>按用途做二次权限判定：特性层只保证登录与任一域权限，这里精确到 menu / ware。</summary>
        private bool CheckUsage(string usage, string action, out IHttpActionResult denied)
        {
            denied = null;
            var menu = IsMenu(usage);
            var code = Prefix(usage) + ":" + action;
            // 类别的新增与修改在菜单/商品两侧都归“编辑”位，删除单独授权
            if (BsPermission.Has(CurrentUser, code)) return true;
            denied = BsApi.Forbidden($"缺少权限：{code}");
            return false;
        }
    }

    public class ConsumeWareTypeRow
    {
        public string typeNo { get; set; }
        public string typeName { get; set; }
        public string remark { get; set; }
        public int typeMode { get; set; }
        public bool enabled { get; set; }
        public int sortNo { get; set; }
        public int sfCount { get; set; }
        public int xfCount { get; set; }
        public int refCount { get; set; }
        public string usage { get; set; }
        public bool modeMismatch { get; set; }
    }

    public class ConsumeWareTypeRequest
    {
        public string Usage { get; set; }
        public string TypeName { get; set; }
        public string Remark { get; set; }
        public int? SortNo { get; set; }
        public bool? Enabled { get; set; }
    }
}
