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
    /// 键值设置：XF_KeyType（Key_Type + Key_Value 复合主键，没有单独的组表，组名逐行重复）。
    /// BS 端改为“整组全量替换 + 批量填充”，写入结果与 CS 完全一致；
    /// CS 保存后会调用 XF_pd_UpdatekeyInfo 从临时表重建键值，该过程依赖 CS 界面的透视临时表，
    /// BS 不调用它（直接写最终表），因此结果相同且不会误删数据。
    /// </summary>
    [RoutePrefix("api/consume/key-values")]
    public class BsConsumeKeyValuesController : BsConsumeControllerBase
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

        /// <summary>GET api/consume/key-values：组列表，含键位数与引用终端数。</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("consume:keyvalue:view")]
        public IHttpActionResult List(string keyword = null)
        {
            var db = OpenDb();
            var where = string.Empty;
            var parameters = new List<SqlParameter>();
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                where = " WHERE (Key_TypeName LIKE @key OR CAST(Key_Type AS VARCHAR(10)) LIKE @key)";
                parameters.Add(SqlSession.P("@key", "%" + ConsumeRules.Trim(keyword) + "%"));
            }

            var items = db.Query<ConsumeKeyGroupRow>(@"
    SELECT Key_Type AS keyType, MAX(Key_TypeName) AS keyTypeName, COUNT(1) AS keyCount,
           ISNULL(MAX(Key_Fund), 0) AS maxFund, ISNULL(SUM(Key_Fund), 0) AS totalFund,
           (SELECT COUNT(1) FROM dbo.ST_MOC m WHERE m.Key_Type = k.Key_Type) AS mocCount
      FROM dbo.XF_KeyType k" + where + @"
     GROUP BY Key_Type
     ORDER BY Key_Type", parameters.ToArray());

            return BsApi.Ok(new { total = items.Count, items });
        }

        /// <summary>GET api/consume/key-values/{keyType}：某组的键位明细。</summary>
        [HttpGet]
        [Route("{keyType}")]
        [BsRequire("consume:keyvalue:view")]
        public IHttpActionResult Detail(int keyType)
        {
            var db = OpenDb();
            var items = db.Query<ConsumeKeyItemRow>(@"
    SELECT Key_Type AS keyType, Key_Value AS keyValue, Key_TypeName AS keyTypeName, Key_Fund AS keyFund, Remark AS remark
      FROM dbo.XF_KeyType WHERE Key_Type = @type ORDER BY Key_Value", SqlSession.P("@type", keyType));
            if (items.Count == 0) return BsApi.Fail((HttpStatusCode)404, "40404", "键值组不存在，可能已被他人删除");

            var mocs = db.Query<ConsumeCodeRow>(
                    "SELECT MOC_No AS code, MOC_Name AS name FROM dbo.ST_MOC WHERE Key_Type = @type ORDER BY MOC_No",
                    SqlSession.P("@type", keyType))
                .Select(row => (row.code ?? string.Empty) + " " + (row.name ?? string.Empty)).ToList();

            var values = items.Select(item => item.keyValue).OrderBy(value => value).ToList();
            var gaps = new List<int>();
            if (values.Count > 0)
            {
                for (var i = 1; i <= values.Max(); i++)
                    if (!values.Contains(i)) gaps.Add(i);
            }

            return BsApi.Ok(new
            {
                keyType,
                keyTypeName = items[0].keyTypeName,
                items,
                mocCount = mocs.Count,
                mocs,
                deletable = mocs.Count == 0,
                gaps,
                gapHint = gaps.Count == 0 ? null : $"键位编号不连续（缺少 {string.Join("、", gaps.Take(10))}），只提示不阻断保存",
            });
        }

        /// <summary>POST api/consume/key-values：新增组（含初始键位）。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("consume:keyvalue:create")]
        public IHttpActionResult Create(ConsumeKeyGroupRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var name = ConsumeRules.TrimName(request.KeyTypeName);
            if (name.Length == 0) return BsApi.BadRequest("组名不能为空");
            if (name.Length > 20) return BsApi.BadRequest("组名不得超过 20 个字符");

            var count = request.KeyCount ?? 8;
            if (count < 1 || count > ConsumeRules.KeyValueLimit)
                return BsApi.BadRequest($"键位数必须在 1 到 {ConsumeRules.KeyValueLimit} 之间");

            var db = OpenDb();
            db.Begin();
            try
            {
                var duplicated = db.ScalarInt(
                    "SELECT COUNT(DISTINCT Key_Type) FROM dbo.XF_KeyType WHERE REPLACE(RTRIM(LTRIM(Key_TypeName)), N' ', N'') = @name",
                    SqlSession.P("@name", name.Replace(" ", string.Empty)));
                if (duplicated > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40402", $"键值组名称“{name}”已存在，请换一个名称");
                }

                var keyType = db.ScalarInt("SELECT ISNULL(MAX(Key_Type), 0) + 1 FROM dbo.XF_KeyType WITH (UPDLOCK, HOLDLOCK)");
                for (var i = 1; i <= count; i++)
                {
                    db.Exec(@"INSERT INTO dbo.XF_KeyType (Key_Type, Key_Value, Key_TypeName, Key_Fund, Remark)
    VALUES (@type, @value, @name, 0, NULL)",
                        SqlSession.P("@type", keyType),
                        SqlSession.P("@value", i),
                        SqlSession.P("@name", name));
                }

                ConsumeLog.Write(db, "XF_KeyType", keyType.ToString(CultureInfo.InvariantCulture), "CREATE", null, null,
                    $"新增键值组 {keyType} {name}，初始 {count} 个键位", CurrentUser, ClientIp);
                db.Commit();

                BsAudit.Log("consume-keyvalue", "create", "keytype", keyType.ToString(CultureInfo.InvariantCulture), null, request);
                return BsApi.Ok(new { keyType, keyTypeName = name, keyCount = count });
            }
            catch
            {
                db.Rollback();
                throw;
            }
        }

        /// <summary>PUT api/consume/key-values/{keyType}：改组名（整组一起改，避免同组名称不一致）。</summary>
        [HttpPut]
        [Route("{keyType}")]
        [BsRequire("consume:keyvalue:update")]
        public IHttpActionResult Rename(int keyType, ConsumeKeyGroupRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var name = ConsumeRules.TrimName(request.KeyTypeName);
            if (name.Length == 0) return BsApi.BadRequest("组名不能为空");
            if (name.Length > 20) return BsApi.BadRequest("组名不得超过 20 个字符");

            var db = OpenDb();
            var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_KeyType WHERE Key_Type = @type",
                SqlSession.P("@type", keyType)) > 0;
            if (!exists) return BsApi.Fail((HttpStatusCode)404, "40404", "键值组不存在，可能已被他人删除");

            db.Begin();
            try
            {
                var duplicated = db.ScalarInt(@"
    SELECT COUNT(1) FROM dbo.XF_KeyType
     WHERE Key_Type <> @type AND REPLACE(RTRIM(LTRIM(Key_TypeName)), N' ', N'') = @name",
                    SqlSession.P("@type", keyType), SqlSession.P("@name", name.Replace(" ", string.Empty)));
                if (duplicated > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)400, "40402", $"键值组名称“{name}”已存在，请换一个名称");
                }

                db.Exec("UPDATE dbo.XF_KeyType SET Key_TypeName = @name WHERE Key_Type = @type",
                    SqlSession.P("@name", name), SqlSession.P("@type", keyType));
                ConsumeLog.Write(db, "XF_KeyType", keyType.ToString(CultureInfo.InvariantCulture), "UPDATE", "Key_TypeName",
                    null, name, CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-keyvalue", "rename", "keytype", keyType.ToString(CultureInfo.InvariantCulture), null, new { name });
            return BsApi.Ok(new { keyType, keyTypeName = name });
        }

        /// <summary>PUT api/consume/key-values/{keyType}/items：全量替换键位。</summary>
        [HttpPut]
        [Route("{keyType}/items")]
        [BsRequire("consume:keyvalue:update")]
        public IHttpActionResult ReplaceItems(int keyType, ConsumeKeyItemsRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var items = request.Items ?? new List<ConsumeKeyItemRow>();
            var error = ValidateItems(items);
            if (error != null) return error;

            var db = OpenDb();
            var group = db.Scalar("SELECT MAX(Key_TypeName) FROM dbo.XF_KeyType WHERE Key_Type = @type",
                SqlSession.P("@type", keyType)) as string;
            if (string.IsNullOrWhiteSpace(group)) return BsApi.Fail((HttpStatusCode)404, "40404", "键值组不存在，可能已被他人删除");

            db.Begin();
            try
            {
                db.Exec("DELETE FROM dbo.XF_KeyType WHERE Key_Type = @type", SqlSession.P("@type", keyType));
                foreach (var item in items)
                {
                    db.Exec(@"INSERT INTO dbo.XF_KeyType (Key_Type, Key_Value, Key_TypeName, Key_Fund, Remark)
    VALUES (@type, @value, @name, @fund, @remark)",
                        SqlSession.P("@type", keyType),
                        SqlSession.P("@value", item.keyValue),
                        SqlSession.P("@name", ConsumeRules.Cut(group, 20)),
                        SqlSession.P("@fund", item.keyFund ?? 0m),
                        SqlSession.P("@remark", ConsumeRules.Cut(item.remark, 20)));
                }

                ConsumeLog.Write(db, "XF_KeyType", keyType.ToString(CultureInfo.InvariantCulture), "UPDATE", "Key_Fund",
                    null, $"共 {items.Count} 个键位", CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-keyvalue", "replace-items", "keytype", keyType.ToString(CultureInfo.InvariantCulture), null, new { count = items.Count });
            return BsApi.Ok(new { keyType, count = items.Count });
        }

        /// <summary>POST api/consume/key-values/{keyType}/fill：批量填充（起始金额 + 步长）。</summary>
        [HttpPost]
        [Route("{keyType}/fill")]
        [BsRequire("consume:keyvalue:update")]
        public IHttpActionResult Fill(int keyType, ConsumeKeyFillRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var start = request.StartFund ?? 0m;
            var step = request.Step ?? 0m;
            var count = request.Count ?? 0;
            if (count < 1 || count > ConsumeRules.KeyValueLimit)
                return BsApi.BadRequest($"键位数必须在 1 到 {ConsumeRules.KeyValueLimit} 之间");
            if (start < 0m || start > 10000m) return BsApi.BadRequest("起始金额必须在 0 到 10000 之间");

            var db = OpenDb();
            var group = db.Scalar("SELECT MAX(Key_TypeName) FROM dbo.XF_KeyType WHERE Key_Type = @type",
                SqlSession.P("@type", keyType)) as string;
            if (string.IsNullOrWhiteSpace(group)) return BsApi.Fail((HttpStatusCode)404, "40404", "键值组不存在，可能已被他人删除");

            var preview = new List<object>();
            for (var i = 0; i < count; i++)
            {
                var fund = start + step * i;
                if (fund < 0m || fund > 10000m)
                    return BsApi.BadRequest($"第 {i + 1} 个键位金额 {fund:0.00} 超出 0–10000 区间，请调整起始金额或步长");
                preview.Add(new { keyValue = i + 1, keyFund = fund });
            }

            if (!request.Preview)
            {
                db.Begin();
                try
                {
                    db.Exec("DELETE FROM dbo.XF_KeyType WHERE Key_Type = @type", SqlSession.P("@type", keyType));
                    for (var i = 0; i < count; i++)
                    {
                        db.Exec(@"INSERT INTO dbo.XF_KeyType (Key_Type, Key_Value, Key_TypeName, Key_Fund, Remark)
    VALUES (@type, @value, @name, @fund, NULL)",
                            SqlSession.P("@type", keyType),
                            SqlSession.P("@value", i + 1),
                            SqlSession.P("@name", ConsumeRules.Cut(group, 20)),
                            SqlSession.P("@fund", start + step * i));
                    }

                    ConsumeLog.Write(db, "XF_KeyType", keyType.ToString(CultureInfo.InvariantCulture), "UPDATE", "Key_Fund",
                        null, $"批量填充 {count} 个键位（{start:0.00} 起、步长 {step:0.00}）", CurrentUser, ClientIp);
                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }

                BsAudit.Log("consume-keyvalue", "fill", "keytype", keyType.ToString(CultureInfo.InvariantCulture), null, new { count, start, step });
            }

            return BsApi.Ok(new { keyType, count, preview, executed = !request.Preview });
        }

        /// <summary>DELETE api/consume/key-values/{keyType}：删除整组，被终端引用时拒绝。</summary>
        [HttpDelete]
        [Route("{keyType}")]
        [BsRequire("consume:keyvalue:delete")]
        public IHttpActionResult Delete(int keyType)
        {
            var db = OpenDb();
            db.Begin();
            try
            {
                var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_KeyType WITH (UPDLOCK) WHERE Key_Type = @type",
                    SqlSession.P("@type", keyType)) > 0;
                if (!exists)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)404, "40404", "键值组不存在，可能已被他人删除");
                }

                var refs = ConsumeRef.KeyTypeRefs(db, keyType);
                if (refs.Count > 0)
                {
                    db.Rollback();
                    return BsApi.Fail((HttpStatusCode)409, "40403",
                        $"该键值组被 {string.Join("、", refs)} 引用，删除后这些终端将无键值可用；请先改用其它键值组");
                }

                db.Exec("DELETE FROM dbo.XF_KeyType WHERE Key_Type = @type", SqlSession.P("@type", keyType));
                ConsumeLog.Write(db, "XF_KeyType", keyType.ToString(CultureInfo.InvariantCulture), "DELETE", null, null,
                    "删除整组键值", CurrentUser, ClientIp);
                db.Commit();
            }
            catch
            {
                db.Rollback();
                throw;
            }

            BsAudit.Log("consume-keyvalue", "delete", "keytype", keyType.ToString(CultureInfo.InvariantCulture), null, null);
            return BsApi.Ok(new { keyType });
        }

        private static IHttpActionResult ValidateItems(List<ConsumeKeyItemRow> items)
        {
            if (items.Count == 0) return BsApi.BadRequest("每组至少需要 1 个键位");
            if (items.Count > ConsumeRules.KeyValueLimit)
                return BsApi.BadRequest($"每组最多 {ConsumeRules.KeyValueLimit} 个键位");

            var seen = new HashSet<int>();
            foreach (var item in items)
            {
                if (item.keyValue < 1 || item.keyValue > ConsumeRules.KeyValueLimit)
                    return BsApi.BadRequest($"键位编号必须是 1 到 {ConsumeRules.KeyValueLimit} 的整数");
                if (!seen.Add(item.keyValue)) return BsApi.Fail((HttpStatusCode)400, "40402", $"键位编号 {item.keyValue} 重复");
                var fund = item.keyFund ?? 0m;
                if (fund < 0m || fund > 10000m)
                    return BsApi.BadRequest($"键位 {item.keyValue} 的金额必须在 0 到 10000 之间");
            }
            return null;
        }
    }

    public class ConsumeKeyGroupRow
    {
        public int keyType { get; set; }
        public string keyTypeName { get; set; }
        public int keyCount { get; set; }
        public decimal maxFund { get; set; }
        public decimal totalFund { get; set; }
        public int mocCount { get; set; }
    }

    public class ConsumeKeyItemRow
    {
        public int keyType { get; set; }
        public int keyValue { get; set; }
        public string keyTypeName { get; set; }
        public decimal? keyFund { get; set; }
        public string remark { get; set; }
    }

    public class ConsumeKeyGroupRequest
    {
        public string KeyTypeName { get; set; }
        public int? KeyCount { get; set; }
    }

    public class ConsumeKeyItemsRequest
    {
        public List<ConsumeKeyItemRow> Items { get; set; }
    }

    public class ConsumeKeyFillRequest
    {
        public decimal? StartFund { get; set; }
        public decimal? Step { get; set; }
        public int? Count { get; set; }
        public bool Preview { get; set; }
    }
}
