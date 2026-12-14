using System;
using System.Collections.Generic;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Consume
{
    /// <summary>
    /// 消费管理控制器的公共基类。
    /// NetCore 版在方法内用 using 声明会话，WebAPI 2 没有等价的语法糖，
    /// 这里把 SqlSession 的生命周期提升到「请求级」：由 WebAPI 在请求结束时调用 Dispose 统一释放。
    /// 事务仍由各方法显式 Commit / Rollback，未提交的事务随连接释放自动回滚，语义与 using 一致。
    /// </summary>
    public abstract class BsConsumeControllerBase : ApiController
    {
        private readonly List<IDisposable> _resources = new List<IDisposable>();

        /// <summary>打开数据库会话，随请求结束自动释放。</summary>
        protected SqlSession OpenDb()
        {
            var session = SqlAccess.Open();
            _resources.Add(session);
            return session;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                for (var i = _resources.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        _resources[i].Dispose();
                    }
                    catch
                    {
                        // 释放失败不应影响请求结果
                    }
                }
                _resources.Clear();
            }
            base.Dispose(disposing);
        }
    }
}
