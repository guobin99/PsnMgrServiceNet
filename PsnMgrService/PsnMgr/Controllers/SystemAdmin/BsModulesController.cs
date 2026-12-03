using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Web.Http;
using Newtonsoft.Json;
using PsnMgr.Bs;
using PsnMgr.Models;

namespace PsnMgr.Controllers.SystemAdmin
{
    /// <summary>
    /// 模块启用管理：控制考勤、门禁、消费、订餐、访客等业务域是否在 BS 端可用。
    /// 只读写 BS_Module，不修改 CS 的 ST_SubSystem / ST_SubSysRight。
    /// </summary>
    [RoutePrefix("api/system/modules")]
    [Authorize]
    public class BsModulesController : ApiController
    {
        /// <summary>GET api/system/modules：管理页列表，含版本号与启用清单。</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("system:module:view")]
        public IHttpActionResult List()
        {
            var items = BsModules.List();
            var version = BsModules.GetVersion();
            return BsApi.Ok(new
            {
                version,
                modules = items.Where(m => m.Enabled).Select(m => m.Module_Key).ToArray(),
                items = items.Select(m => new
                {
                    moduleKey = m.Module_Key,
                    moduleName = m.Module_Name,
                    csSystemNo = m.Cs_System_No,
                    enabled = m.Enabled,
                    isCore = m.Is_Core,
                    sortNo = m.Sort_No,
                    remark = m.Remark,
                    updateUser = m.Update_User,
                    updateTime = m.Update_Time == default(DateTime) ? null : m.Update_Time.ToString("yyyy-MM-dd HH:mm:ss")
                })
            });
        }

        /// <summary>GET api/system/modules/enabled：任意已登录用户可用，供前端启动与刷新时过滤导航。</summary>
        [HttpGet]
        [Route("enabled")]
        public IHttpActionResult Enabled()
        {
            return BsApi.Ok(new
            {
                version = BsModules.GetVersion(),
                modules = BsModules.Enabled()
            });
        }

        /// <summary>PUT api/system/modules：批量保存开关；核心模块不可关闭，保存后版本自增。</summary>
        [HttpPut]
        [Route("")]
        [BsRequire("system:module:update")]
        public IHttpActionResult Save([FromBody] ModuleSaveRequest request)
        {
            if (request == null || request.Items == null || request.Items.Count == 0)
            {
                return BsApi.BadRequest("模块开关不能为空");
            }

            var userNo = BsIdentity.CurrentUserNo();
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized(null);

            using (var bs = new BsDbContext())
            {
                var rows = bs.BS_Module.ToList();
                var lookup = rows.ToDictionary(m => m.Module_Key, StringComparer.OrdinalIgnoreCase);
                var changes = new List<ModuleChange>();

                foreach (var item in request.Items)
                {
                    var key = (item.ModuleKey ?? string.Empty).Trim();
                    if (key.Length == 0) return BsApi.BadRequest("模块键不能为空");

                    BS_Module row;
                    if (!lookup.TryGetValue(key, out row)) return BsApi.BadRequest("未知模块：" + key);
                    if (row.Is_Core && !item.Enabled)
                    {
                        return BsApi.BadRequest("核心模块「" + row.Module_Name + "」不允许关闭");
                    }
                    if (row.Enabled == item.Enabled) continue;

                    changes.Add(new ModuleChange
                    {
                        Row = row,
                        Before = row.Enabled,
                        After = item.Enabled
                    });
                }

                if (changes.Count == 0)
                {
                    return BsApi.Ok(new
                    {
                        version = BsModules.GetVersion(),
                        modules = BsModules.Enabled()
                    }, "模块状态没有变化");
                }

                var now = DateTime.Now;
                foreach (var change in changes)
                {
                    change.Row.Enabled = change.After;
                    change.Row.Update_User = BsOrg.Truncate(userNo, 20);
                    change.Row.Update_Time = now;
                }

                var version = BsModules.BumpVersion(bs);
                bs.SaveChanges();
                BsModules.Invalidate();

                BsAudit.Log(
                    "module",
                    "saveModules",
                    "module",
                    null,
                    changes.Select(c => new { moduleKey = c.Row.Module_Key, enabled = c.Before }).ToList(),
                    changes.Select(c => new { moduleKey = c.Row.Module_Key, enabled = c.After }).ToList());

                return BsApi.Ok(new
                {
                    version,
                    modules = BsModules.Enabled()
                }, "模块开关已保存");
            }
        }

        private class ModuleChange
        {
            public BS_Module Row { get; set; }
            public bool Before { get; set; }
            public bool After { get; set; }
        }
    }

    public class ModuleSaveRequest
    {
        public List<ModuleSaveItem> Items { get; set; }
    }

    public class ModuleSaveItem
    {
        [JsonProperty("moduleKey")]
        public string ModuleKey { get; set; }

        [JsonProperty("enabled")]
        public bool Enabled { get; set; }
    }
}
