using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.IO;
using System.Linq;
using System.Text;
using System.Web;
using System.Web.Http;
using System.Web.Mvc;
using System.Web.Optimization;
using System.Web.Routing;
using log4net;
using log4net.Config;
using PsnMgr.Models;

namespace PsnMgr
{
    public class WebApiApplication : System.Web.HttpApplication
    {
        protected void Application_Start()
        {
            // 加载 log4net 配置文件
            var logConfigPath = Server.MapPath("~/log4net.config");
            XmlConfigurator.ConfigureAndWatch(new FileInfo(logConfigPath));

            // 其他 Web API 配置...
            //GlobalConfiguration.Configure(WebApiConfig.Register);

            AreaRegistration.RegisterAllAreas();
            GlobalConfiguration.Configure(WebApiConfig.Register);
            FilterConfig.RegisterGlobalFilters(GlobalFilters.Filters);
            RouteConfig.RegisterRoutes(RouteTable.Routes);
            BundleConfig.RegisterBundles(BundleTable.Bundles);

            // 执行数据库更新脚本
            RunDatabaseUpdates();

            // 启动同步任务执行器：轮询 BS_SyncLog 的待执行记录并真正执行
            PsnMgr.Bs.SyncTaskRunner.Start();
            // 启动考勤排班后台作业轮询器（按班次安排的大批量异步作业）
            PsnMgrService.Services.Attendance.AttendanceJobTimer.Start();
        }

        protected void Application_End()
        {
            PsnMgrService.Services.Attendance.AttendanceJobTimer.Stop();
            PsnMgr.Bs.SyncTaskRunner.Stop();
        }

        protected void Application_Error(object sender, EventArgs e)
        {
            var ex = Server.GetLastError();
            var logger = LogManager.GetLogger("Global");
            logger.Error("Unhandled exception", ex);
        }


        private void RunDatabaseUpdates()
        {
            // 确保只在启动时执行一次（例如加锁或检查标志）
            // 为防止重复执行，可以记录一个版本标记到数据库
            try
            {
                var scriptPath = HttpContext.Current.Server.MapPath("~/App_Data/update.sql");
                if (!File.Exists(scriptPath))
                    return;

                // 不能直接用 File.ReadAllText：它无 BOM 时一律按 UTF-8 解码，
                // GBK 脚本里的中文会被解成 U+FFFD，执行后写进 SQL Server 就是乱码。
                string script = ReadScriptText(scriptPath);
                LogManager.GetLogger("Global").Info(
                    "已读取数据库更新脚本 " + scriptPath + "，字符数 " + script.Length);
                //private PsnMgrEntities db = new PsnMgrEntities();
                using (var dbContext = new PsnMgrEntities()) // 替换为你的 DbContext 类型
                {
                    ExecuteSplitScript(dbContext, script);
                }
            }
            catch (Exception ex)
            {
                // 记录日志，不要阻塞应用启动（根据需求决定是否抛出）
                // 建议记录日志后仍然继续启动，或抛出异常阻止启动
                throw new InvalidOperationException("数据库更新失败", ex);
            }
        }

        /// <summary>
        /// 读取 SQL 脚本：先按 BOM 判定 UTF-8 / UTF-16；无 BOM 时先按严格 UTF-8 解码，
        /// 遇到非法字节序列（典型是 GBK 脚本）再回退 GB18030。
        /// </summary>
        private static string ReadScriptText(string path)
        {
            byte[] raw = File.ReadAllBytes(path);

            // 循环剥离全部前导 UTF-8 BOM：历史上出现过双 BOM，只剥一个会把 U+FEFF 带进 SQL 文本
            int offset = 0;
            while (raw.Length - offset >= 3
                && raw[offset] == 0xEF && raw[offset + 1] == 0xBB && raw[offset + 2] == 0xBF)
                offset += 3;
            if (offset > 0)
                return Encoding.UTF8.GetString(raw, offset, raw.Length - offset);
            if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
                return Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
            if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2);

            try
            {
                // throwOnInvalidBytes: true，GBK 文本几乎必然在这里抛异常，从而走下面的回退
                return new UTF8Encoding(false, true).GetString(raw);
            }
            catch (DecoderFallbackException)
            {
                return GbkEncoding().GetString(raw);
            }
        }

        /// <summary>GB18030 兼容 GBK/GB2312；个别精简系统没有 54936 时退回 936</summary>
        private static Encoding GbkEncoding()
        {
            try { return Encoding.GetEncoding(54936); }
            catch (ArgumentException) { return Encoding.GetEncoding(936); }
        }

        private void ExecuteSplitScript(DbContext context, string script)
        {
            // 按行拆分，合并出以 "GO" 作为分隔符的语句块
            var statements = new List<string>();
            var currentStatement = new StringBuilder();
            // 统一换行：脚本可能是 LF/CRLF/CR，只按 Environment.NewLine 拆会漏拆，整段当成一条语句
            var normalized = script.Replace("\r\n", "\n").Replace('\r', '\n');
            var lines = normalized.Split('\n');

            foreach (var line in lines)
            {
                if (line.Trim().ToUpper() == "GO")
                {
                    if (currentStatement.Length > 0)
                    {
                        statements.Add(currentStatement.ToString());
                        currentStatement.Clear();
                    }
                }
                else
                {
                    currentStatement.AppendLine(line);
                }
            }

            // 添加最后一段（如果没有以 GO 结尾）
            if (currentStatement.Length > 0)
                statements.Add(currentStatement.ToString());

            // 使用事务执行所有语句
            using (var transaction = context.Database.BeginTransaction())
            {
                try
                {
                    foreach (var sql in statements)
                    {
                        // 防御性去掉批首 U+FEFF，避免任何残留 BOM 进入 SQL Server
                        var batch = sql.TrimStart('\uFEFF');
                        if (!string.IsNullOrWhiteSpace(batch))
                            context.Database.ExecuteSqlCommand(batch);
                    }
                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
        }
    }
}
