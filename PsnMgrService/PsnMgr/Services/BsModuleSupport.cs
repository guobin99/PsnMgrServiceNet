using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Net;
using System.Web;
using System.Web.Http;
using System.Web.Http.Controllers;
using System.Web.Http.Filters;
using log4net;
using PsnMgr.Models;

namespace PsnMgr.Bs
{
    /// <summary>
    /// 业务模块开关读取。缓存键为“模块版本”，保存开关时版本自增后自然失效，
    /// 与 BsPermission 的版本缓存模式保持一致。
    /// </summary>
    public static class BsModules
    {
        private static readonly ILog Logger = LogManager.GetLogger("BsModules");
        public const string VersionKey = "Module.Version";

        /// <summary>脚本未执行或读取异常时的兜底清单：全部启用，避免把用户锁在系统外。</summary>
        private static readonly string[] FallbackKeys =
        {
            "card", "consume", "attendance", "access", "meal", "visitor", "utility", "report", "system"
        };

        /// <summary>管理页列表：按 Sort_No 排序的全部模块。</summary>
        public static List<BS_Module> List()
        {
            try
            {
                using (var bs = new BsDbContext())
                {
                    return bs.BS_Module.AsNoTracking()
                        .OrderBy(m => m.Sort_No)
                        .ThenBy(m => m.Module_Key)
                        .ToList();
                }
            }
            catch (Exception ex)
            {
                Logger.Error("读取 BS_Module 失败，按全部启用处理", ex);
                return FallbackKeys.Select((key, index) => new BS_Module
                {
                    Module_Key = key,
                    Module_Name = key,
                    Enabled = true,
                    Is_Core = key == "card" || key == "system",
                    Sort_No = (index + 1) * 10,
                    Update_Time = DateTime.Now
                }).ToList();
            }
        }

        /// <summary>已启用模块键；供菜单过滤与接口拦截共用。</summary>
        public static string[] Enabled()
        {
            var version = GetVersion();
            var cacheKey = "bs:modules:" + version;
            var cache = HttpRuntime.Cache;
            var cached = cache == null ? null : cache[cacheKey] as string[];
            if (cached != null) return cached;

            string[] result;
            try
            {
                using (var bs = new BsDbContext())
                {
                    result = bs.BS_Module.AsNoTracking()
                        .Where(m => m.Enabled)
                        .OrderBy(m => m.Sort_No)
                        .Select(m => m.Module_Key)
                        .ToArray();
                }
            }
            catch (Exception ex)
            {
                Logger.Error("读取 BS_Module 启用清单失败，按全部启用处理", ex);
                result = FallbackKeys;
            }

            if (cache != null) cache.Insert(cacheKey, result, null, DateTime.Now.AddMinutes(5), TimeSpan.Zero);
            return result;
        }

        /// <summary>接口过滤器使用的同步判断；未声明模块的请求一律放行。</summary>
        public static bool IsEnabled(string moduleKey)
        {
            if (string.IsNullOrWhiteSpace(moduleKey)) return true;
            return Enabled().Any(key => string.Equals(key, moduleKey, StringComparison.OrdinalIgnoreCase));
        }

        public static int GetVersion()
        {
            try
            {
                using (var bs = new BsDbContext())
                {
                    var row = bs.BS_SysConfig.AsNoTracking().FirstOrDefault(c => c.Config_Key == VersionKey);
                    int version;
                    if (row == null || !int.TryParse(row.Config_Value, out version)) return 1;
                    return version <= 0 ? 1 : version;
                }
            }
            catch (Exception ex)
            {
                Logger.Error("读取模块版本失败，按版本 1 处理", ex);
                return 1;
            }
        }

        /// <summary>保存开关后自增版本，使启用清单缓存失效。</summary>
        public static int BumpVersion(BsDbContext bs)
        {
            var row = bs.BS_SysConfig.FirstOrDefault(c => c.Config_Key == VersionKey);
            if (row == null)
            {
                bs.BS_SysConfig.Add(new BS_SysConfig
                {
                    Config_Key = VersionKey,
                    Config_Value = "2",
                    Remark = "模块开关版本",
                    Update_Time = DateTime.Now
                });
                return 2;
            }

            int current;
            if (!int.TryParse(row.Config_Value, out current) || current <= 0) current = 1;
            current++;
            row.Config_Value = current.ToString();
            row.Update_Time = DateTime.Now;
            return current;
        }

        /// <summary>清理模块缓存，无需等待版本键过期。</summary>
        public static void Invalidate()
        {
            try
            {
                var cache = HttpRuntime.Cache;
                if (cache == null) return;
                var enumerator = cache.GetEnumerator();
                var keys = new List<string>();
                while (enumerator.MoveNext())
                {
                    var key = enumerator.Key as string;
                    if (key != null && key.StartsWith("bs:modules:", StringComparison.Ordinal)) keys.Add(key);
                }
                foreach (var key in keys) cache.Remove(key);
            }
            catch (Exception ex)
            {
                Logger.Warn("清理模块缓存失败", ex);
            }
        }
    }

    /// <summary>
    /// 模块开关过滤器：声明在控制器或 Action 上，模块停用时返回 40303。
    /// 只用于业务模块控制器；登录、模块管理、系统管理等基础链路不得标注。
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
    public class BsRequireModuleAttribute : AuthorizationFilterAttribute
    {
        private readonly string _moduleKey;
        private readonly string _moduleName;

        public BsRequireModuleAttribute(string moduleKey, string moduleName = null)
        {
            _moduleKey = moduleKey;
            _moduleName = moduleName;
        }

        public override void OnAuthorization(HttpActionContext actionContext)
        {
            bool enabled;
            try
            {
                enabled = BsModules.IsEnabled(_moduleKey);
            }
            catch (Exception ex)
            {
                // 开关读取异常时放行，避免基础业务被误锁死
                LogManager.GetLogger("BsRequireModule").Error("模块开关校验失败：" + _moduleKey, ex);
                return;
            }

            if (enabled) return;

            var label = string.IsNullOrWhiteSpace(_moduleName) ? _moduleKey : _moduleName;
            actionContext.Response = BsApi.Response(HttpStatusCode.Forbidden, "40303", "模块未启用：" + label);
        }
    }
}
