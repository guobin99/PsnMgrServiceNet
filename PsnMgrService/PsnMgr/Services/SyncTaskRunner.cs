using System;
using System.Collections.Generic;
using System.Configuration;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Threading;
using log4net;
using Newtonsoft.Json;
using PsnMgr.Controllers.SystemAdmin;

namespace PsnMgr.Bs
{
    /// <summary>
    /// 同步任务执行器：轮询 BS_SyncLog 中 Status=0 的待执行记录，抢占后按任务与端点类型执行，
    /// 回写状态、耗时、请求/响应摘要，并同步 BS_MaintJob 进度与步骤日志。
    ///
    /// 状态约定（与 BsSyncLogsController 的映射一致）：
    /// 0=待执行，4=执行中，1=成功，2=失败，3=部分成功。
    ///
    /// 多实例部署时，靠 UPDATE ... WHERE ID_KEY = @id AND Status = 0 的原子性抢占，不会重复执行。
    /// </summary>
    public static class SyncTaskRunner
    {
        private const int StatusSuccess = 1;
        private const int StatusFailed = 2;
        private const int StatusPartial = 3;

        private static readonly ILog Log = LogManager.GetLogger("SyncTaskRunner");

        /// <summary>共享 HttpClient；单次请求超时由任务/端点配置控制，这里禁用全局超时。</summary>
        private static readonly HttpClient Http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        private static readonly object Gate = new object();
        private static Timer _timer;
        private static int _running;

        public static void Start()
        {
            lock (Gate)
            {
                if (_timer != null) return;
                if (!ReadBool("Sync.RunnerEnabled", true))
                {
                    Log.Info("同步任务执行器已禁用（Sync.RunnerEnabled=false）");
                    return;
                }
                var interval = ReadInt("Sync.RunnerIntervalSeconds", 5, 2, 300);
                var delay = ReadInt("Sync.RunnerStartupDelaySeconds", 10, 0, 600);
                _timer = new Timer(Tick, null, TimeSpan.FromSeconds(delay), TimeSpan.FromSeconds(interval));
                Log.Info("同步任务执行器已启动：启动延迟 " + delay + "s，扫描间隔 " + interval + "s");
            }
        }

        public static void Stop()
        {
            lock (Gate)
            {
                if (_timer == null) return;
                _timer.Dispose();
                _timer = null;
                Log.Info("同步任务执行器已停止");
            }
        }

        private static void Tick(object state)
        {
            // 上一轮还没跑完就跳过，避免重入
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;
            try
            {
                RunOnce();
            }
            catch (Exception ex)
            {
                Log.Error("同步任务执行器本轮异常", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        }

        private static void RunOnce()
        {
            var batch = ReadInt("Sync.RunnerBatch", 5, 1, 50);
            using (var db = SqlAccess.Open())
            {
                var rows = db.Query<PendingRow>(
                    @"SELECT TOP (@n) ID_KEY AS Id, Task_Code AS TaskCode, Sync_Type AS SyncType,
                             Direction AS Direction, Target AS Target, Target_Key AS TargetKey,
                             Retry_Count AS RetryCount, Trace_ID AS TraceId
                        FROM dbo.BS_SyncLog
                       WHERE Status = 0 AND Create_Time <= DATEADD(SECOND, -3, GETDATE())
                       ORDER BY ID_KEY",
                    SqlSession.P("@n", batch));

                foreach (var row in rows)
                {
                    // 原子抢占：只有把 0 改成 4 成功的那一个实例才执行
                    var claimed = db.Exec(
                        "UPDATE dbo.BS_SyncLog SET Status = 4, Message = N'执行中', Finish_Time = NULL WHERE ID_KEY = @id AND Status = 0",
                        SqlSession.P("@id", row.Id));
                    if (claimed == 0) continue;

                    ExecuteOne(db, row);
                }
            }
        }

        private static void ExecuteOne(SqlSession db, PendingRow row)
        {
            var stopwatch = Stopwatch.StartNew();
            var status = StatusFailed;
            var message = "";
            string requestBody = null;
            string responseBody = null;
            var taskCode = (row.TaskCode ?? "").Trim();

            try
            {
                if (taskCode.Length == 0)
                {
                    message = "记录缺少任务编码，无法执行";
                }
                else if (string.Equals(taskCode, "LOG_ARCHIVE", StringComparison.OrdinalIgnoreCase))
                {
                    var archived = LogArchiver.Run(db);
                    status = StatusSuccess;
                    message = "归档 " + archived + " 行";
                    responseBody = "{\"archived\":" + archived + "}";
                }
                else
                {
                    var task = db.QuerySingle<TaskRow>(
                        @"SELECT Task_Code AS TaskCode, Task_Type AS TaskType, Endpoint_Code AS EndpointCode,
                                 Direction AS Direction, Batch_Size AS BatchSize, Timeout_Sec AS TimeoutSec
                            FROM dbo.BS_SyncTask WHERE Task_Code = @c",
                        SqlSession.P("@c", taskCode));

                    if (task == null)
                    {
                        message = "同步任务 " + taskCode + " 已不存在";
                    }
                    else
                    {
                        EndpointRow endpoint = null;
                        if (!string.IsNullOrWhiteSpace(task.EndpointCode))
                        {
                            endpoint = db.QuerySingle<EndpointRow>(
                                @"SELECT Endpoint_Code AS EndpointCode, Endpoint_Type AS EndpointType, Base_Url AS BaseUrl,
                                         Is_Enabled AS IsEnabled, Timeout_Sec AS TimeoutSec
                                    FROM dbo.BS_IntegrationEndpoint WHERE Endpoint_Code = @c",
                                SqlSession.P("@c", task.EndpointCode));
                        }

                        var result = Dispatch(db, row, task, endpoint);
                        status = result.Status;
                        message = result.Message;
                        requestBody = result.Request;
                        responseBody = result.Response;
                    }
                }
            }
            catch (Exception ex)
            {
                status = StatusFailed;
                message = "执行异常：" + ex.Message;
                Log.Warn("同步任务 " + taskCode + "（记录 " + row.Id + "）执行异常", ex);
            }

            stopwatch.Stop();
            var elapsed = (int)Math.Min(stopwatch.ElapsedMilliseconds, int.MaxValue);

            try
            {
                db.Exec(
                    @"UPDATE dbo.BS_SyncLog
                         SET Status = @st, Message = @msg, Request_Body = @req, Response_Body = @resp,
                             Elapsed = @elapsed, Finish_Time = GETDATE()
                       WHERE ID_KEY = @id",
                    SqlSession.P("@st", status), SqlSession.P("@msg", Cut(message, 1000)),
                    SqlSession.P("@req", (object)requestBody), SqlSession.P("@resp", (object)responseBody),
                    SqlSession.P("@elapsed", elapsed), SqlSession.P("@id", row.Id));

                if (taskCode.Length > 0)
                {
                    db.Exec(
                        @"UPDATE dbo.BS_SyncTask
                             SET Last_Run_Time = GETDATE(), Last_Status = @st, Last_Message = @msg, Update_Time = GETDATE()
                           WHERE Task_Code = @c",
                        SqlSession.P("@st", status), SqlSession.P("@msg", Cut(message, 500)),
                        SqlSession.P("@c", taskCode));
                }

                UpdateJob(db, row.Id, status, message);
            }
            catch (Exception ex)
            {
                Log.Error("同步任务 " + taskCode + "（记录 " + row.Id + "）回写结果失败", ex);
            }
        }

        /// <summary>按任务与端点类型分派。</summary>
        private static RunResult Dispatch(SqlSession db, PendingRow row, TaskRow task, EndpointRow endpoint)
        {
            if (endpoint == null)
                return RunResult.Fail("任务未绑定集成端点，无法执行");
            if (!endpoint.IsEnabled)
                return RunResult.Fail("端点 " + endpoint.EndpointCode + " 已停用，请先启用");

            var type = (endpoint.EndpointType ?? "").Trim().ToLowerInvariant();
            if (type == "database")
            {
                db.ScalarInt("SELECT 1");
                return RunResult.Ok("数据库端点 " + endpoint.EndpointCode + " 连通，无需外部调用");
            }

            if (string.IsNullOrWhiteSpace(endpoint.BaseUrl))
                return RunResult.Fail("端点 " + endpoint.EndpointCode + " 未配置地址，请在“接口与集成”中填写 Base_Url");

            var taskCode = (row.TaskCode ?? "").Trim();
            var direction = (row.Direction ?? task.Direction ?? "down").Trim().ToLowerInvariant();
            var timeout = Clamp(task.TimeoutSec > 0 ? task.TimeoutSec : endpoint.TimeoutSec, 5, 300);
            var url = BuildUrl(endpoint.BaseUrl, taskCode, direction, row.TargetKey, row.Id);

            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(timeout));
                try
                {
                    if (direction == "up")
                    {
                        using (var response = Http.GetAsync(url, cts.Token).GetAwaiter().GetResult())
                        {
                            var body = ReadBody(response);
                            var result = response.IsSuccessStatusCode
                                ? RunResult.Ok("HTTP " + (int)response.StatusCode + " " + Cut(response.ReasonPhrase, 100))
                                : RunResult.Fail("HTTP " + (int)response.StatusCode + " " + Cut(response.ReasonPhrase, 100));
                            result.Request = url;
                            result.Response = body;
                            return result;
                        }
                    }

                    var payload = JsonConvert.SerializeObject(new
                    {
                        taskCode,
                        direction,
                        batchSize = task.BatchSize,
                        targetKey = row.TargetKey,
                        traceId = row.TraceId,
                        syncId = row.Id,
                    });

                    using (var content = new StringContent(payload, Encoding.UTF8, "application/json"))
                    using (var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content })
                    {
                        request.Headers.TryAddWithoutValidation("X-Task-Code", taskCode);
                        using (var response = Http.SendAsync(request, cts.Token).GetAwaiter().GetResult())
                        {
                            var body = ReadBody(response);
                            var result = response.IsSuccessStatusCode
                                ? RunResult.Ok("HTTP " + (int)response.StatusCode + " " + Cut(response.ReasonPhrase, 100))
                                : RunResult.Fail("HTTP " + (int)response.StatusCode + " " + Cut(response.ReasonPhrase, 100));
                            result.Request = payload;
                            result.Response = body;
                            return result;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return RunResult.Fail("请求超时（" + timeout + "s）");
                }
                catch (Exception ex)
                {
                    return RunResult.Fail("请求失败：" + ex.Message);
                }
            }
        }

        /// <summary>把执行结果回写到由“上传与下载”创建的作业，并追加步骤日志。</summary>
        private static void UpdateJob(SqlSession db, long syncId, int status, string message)
        {
            var jobId = db.ScalarInt(
                "SELECT TOP 1 Job_ID FROM dbo.BS_MaintJob WHERE Job_Type = 'transfer' AND Params_Json LIKE @p ORDER BY Job_ID DESC",
                SqlSession.P("@p", "%\"syncLogId\":" + syncId.ToString(CultureInfo.InvariantCulture) + "%"));
            if (jobId <= 0) return;

            // 作业状态：2=成功，3=失败（部分成功按成功记录，原因写在消息里）
            var jobStatus = status == StatusSuccess || status == StatusPartial ? 2 : 3;
            db.Exec(
                @"UPDATE dbo.BS_MaintJob
                     SET Status = @s, Progress = 100, Finish_Time = GETDATE(), Message = @m
                   WHERE Job_ID = @id",
                SqlSession.P("@s", jobStatus), SqlSession.P("@m", Cut(message, 1000)), SqlSession.P("@id", jobId));

            db.Exec(
                "INSERT INTO dbo.BS_MaintLog (Job_ID, Step, Message, Affected, Log_Time) VALUES (@id, @step, @msg, NULL, GETDATE())",
                SqlSession.P("@id", jobId),
                SqlSession.P("@step", status == StatusSuccess || status == StatusPartial ? "EXECUTE" : "FAILED"),
                SqlSession.P("@msg", Cut(message, 1000)));
        }

        private static string BuildUrl(string baseUrl, string taskCode, string direction, string targetKey, long syncId)
        {
            var separator = baseUrl.IndexOf('?') >= 0 ? "&" : "?";
            var query = new StringBuilder();
            query.Append("taskCode=").Append(Uri.EscapeDataString(taskCode));
            query.Append("&direction=").Append(Uri.EscapeDataString(direction));
            query.Append("&syncId=").Append(syncId.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(targetKey))
                query.Append("&targetKey=").Append(Uri.EscapeDataString(targetKey));
            return baseUrl + separator + query;
        }

        private static string ReadBody(HttpResponseMessage response)
        {
            try
            {
                var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (string.IsNullOrEmpty(text)) return "";
                return text.Length <= 4000 ? text : text.Substring(0, 4000) + "...(已截断)";
            }
            catch
            {
                return "";
            }
        }

        private static string Cut(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Length <= max ? text : text.Substring(0, max);
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            return value > max ? max : value;
        }

        private static int ReadInt(string key, int fallback, int min, int max)
        {
            var raw = ConfigurationManager.AppSettings[key];
            int value;
            if (int.TryParse(raw, out value)) return Clamp(value, min, max);
            return fallback;
        }

        private static bool ReadBool(string key, bool fallback)
        {
            var raw = ConfigurationManager.AppSettings[key];
            bool value;
            if (bool.TryParse(raw, out value)) return value;
            return fallback;
        }

        private sealed class RunResult
        {
            public int Status;
            public string Message;
            public string Request;
            public string Response;

            public static RunResult Ok(string message)
            {
                return new RunResult { Status = StatusSuccess, Message = message ?? "" };
            }

            public static RunResult Fail(string message)
            {
                return new RunResult { Status = StatusFailed, Message = message ?? "" };
            }
        }

        private sealed class PendingRow
        {
            public long Id { get; set; }
            public string TaskCode { get; set; }
            public string SyncType { get; set; }
            public string Direction { get; set; }
            public string Target { get; set; }
            public string TargetKey { get; set; }
            public int RetryCount { get; set; }
            public string TraceId { get; set; }
        }

        private sealed class TaskRow
        {
            public string TaskCode { get; set; }
            public string TaskType { get; set; }
            public string EndpointCode { get; set; }
            public string Direction { get; set; }
            public int BatchSize { get; set; }
            public int TimeoutSec { get; set; }
        }

        private sealed class EndpointRow
        {
            public string EndpointCode { get; set; }
            public string EndpointType { get; set; }
            public string BaseUrl { get; set; }
            public bool IsEnabled { get; set; }
            public int TimeoutSec { get; set; }
        }
    }
}
