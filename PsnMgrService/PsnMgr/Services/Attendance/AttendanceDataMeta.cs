using PsnMgr.Bs;
using System;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>考勤数据与统计报表共用的元数据（不依赖异常处理查看权限码）。</summary>
    public static class KqDataMeta
    {
        public static AttResult Meta(string accountHeader, string userNo)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                var allowed = Att.AllowedDeptIds(db, userNo, out var unrestricted);
                var scopeSet = unrestricted ? null : allowed;

                var classes = Exc.LoadClasses(db).Select(r => new
                {
                    classNo = Att.Str(r["ClassNo"]),
                    className = Att.Str(r["ClassName"]),
                    classType = Att.Str(r["ClassType"]),
                    label = "[" + Att.Str(r["ClassType"]) + "] " + Att.Str(r["ClassNo"]) + " " + Att.Str(r["ClassName"])
                }).ToList();

                var leaveTypes = db.QueryRows("SELECT Kind_No, Kind_Name FROM dbo.KQ_LeaveKind ORDER BY Kind_No")
                    .Select(r => new { kindNo = Att.Trim(r["Kind_No"]), kindName = Att.Trim(r["Kind_Name"]), label = Att.Trim(r["Kind_No"]) + " " + Att.Trim(r["Kind_Name"]) }).ToList();

                var persons = db.QueryRows(@"SELECT sp.Person_ID, sp.Person_No, sp.Person_Name, sp.Dept_ID, ISNULL(d.Dept_Name,'') AS DeptName, ISNULL(sp.Card_No,'') AS Card_No, ISNULL(kp.Person_State,0) AS PersonState
  FROM dbo.ST_Person sp
  LEFT JOIN dbo.KQ_Person kp ON kp.Person_ID=sp.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID=sp.Dept_ID
 WHERE ISNULL(sp.Is_Del,0)=0
 ORDER BY sp.Person_No, sp.Person_ID")
                    .Select(r => new
                    {
                        personId = Att.Int(r["Person_ID"]),
                        personNo = Att.Trim(r["Person_No"]),
                        personName = Att.Trim(r["Person_Name"]),
                        deptId = Att.Int(r["Dept_ID"]),
                        deptName = Att.Trim(r["DeptName"]),
                        cardNo = Att.Trim(r["Card_No"]),
                        personState = Att.Int(r["PersonState"]),
                        label = Att.Trim(r["Person_No"]) + " " + Att.Trim(r["Person_Name"]) + (Att.Trim(r["DeptName"]).Length > 0 ? "（" + Att.Trim(r["DeptName"]) + "）" : string.Empty) + (Att.Int(r["PersonState"]) != 0 ? "[停用]" : "")
                    })
                    .Where(p => scopeSet == null || scopeSet.Contains(p.deptId))
                    .Take(20000)
                    .ToList();

                var mocs = db.QueryRows("SELECT MOC_No, MOC_Name, KQ_MocType, KQ_UseType, IP_Addr FROM dbo.ST_MOC WHERE System_No='KQ' ORDER BY MOC_No")
                    .Select(r => new { mocNo = Att.Trim(r["MOC_No"]), mocName = Att.Trim(r["MOC_Name"]), kqMocType = Att.Int(r["KQ_MocType"]), kqUseType = Att.Int(r["KQ_UseType"]), ipAddr = Att.Trim(r["IP_Addr"]), label = Att.Trim(r["MOC_No"]) + " " + Att.Trim(r["MOC_Name"]) }).ToList();

                var serviceAddr = KqDataImport.ResolveService(db, out var serr);

                return AttResult.Success(new
                {
                    account = new
                    {
                        accountCode = ctx.AccountCode,
                        accountName = ctx.AccountName,
                        accountFlag = ctx.AccountFlag,
                        accountFlagText = Att.FlagText(ctx.AccountFlag),
                        dateBgn = ctx.DateBgn,
                        dateEnd = ctx.DateEnd,
                        readOnly = ctx.AccountFlag != 0
                    },
                    canWrite = ctx.AccountFlag == 0,
                    departments = AttendancePersons.DepartmentList(db),
                    persons,
                    classes,
                    leaveTypes,
                    mocs,
                    @params = new
                    {
                        kqOutIn = KqCommon.ParamInt(db, "KQ_OutIn", 61),
                        kqOutLeave = KqCommon.ParamInt(db, "KQ_OutLeave", 31),
                        isAuditing = KqCommon.ParamInt(db, "Is_Auditing", 0),
                        @decimal = KqCommon.ParamInt(db, "Decimal", 2),
                        hourToDay = KqCommon.ParamInt(db, "HourToDay", 1)
                    },
                    serviceAddress = serviceAddr != null ? new { host = serviceAddr.host, port = serviceAddr.port, address = serviceAddr.host + ":" + serviceAddr.port, source = serviceAddr.source, error = serr } : new { host = "", port = 0, address = "", source = "", error = serr }
                });
            }
        }
    }
}
