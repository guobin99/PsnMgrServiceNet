using System;
using System.Threading;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>
    /// .NET Framework 宿主的后台作业轮询器（与 NetCore 的 AttendanceJobWorker 行为一致）：
    /// 每秒轮询排班作业与异常处理批量作业，二者共用同一计时器。
    /// </summary>
    public static class AttendanceJobTimer
    {
        private static Timer _timer;
        private static int _running;

        public static void Start()
        {
            if (_timer != null) return;
            _timer = new Timer(_ =>
            {
                if (Interlocked.Exchange(ref _running, 1) == 1) return;
                try
                {
                    while (AttendanceSchedules.ProcessPendingJobs()) { }
                    while (AttendanceExceptionJobs.ProcessPendingJobs()) { }
                    while (AttendanceDataJobs.ProcessPendingJobs()) { }
                }
                catch
                {
                    // 下个周期重试；错误已由业务审计/日志记录
                }
                finally
                {
                    Interlocked.Exchange(ref _running, 0);
                }
            }, null, 1500, 1000);
        }

        public static void Stop()
        {
            var timer = _timer;
            _timer = null;
            if (timer != null) timer.Dispose();
        }
    }
}
