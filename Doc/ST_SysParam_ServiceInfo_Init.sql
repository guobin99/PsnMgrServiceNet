/* ===================================================================
   客服信息参数初始化脚本（表 ST_SysParam / SQL Server）
   -------------------------------------------------------------------
   用途：H5 与微信小程序的「客服电话」「服务窗口」「服务时间」
         统一改为从后台读取，后台取值为 ST_SysParam 中下面三个参数：
           SYS.ServicePhone   客服电话（展示格式，例如 400-888-8888）
           SYS.ServiceWindow  服务窗口
           SYS.ServiceTime    服务时间
   接口：GET /api/m/service/info
         返回 { servicePhone, servicePhoneTel, serviceWindow, serviceTime }
         （servicePhoneTel 由服务端去掉空格/短横线生成，用于 tel: 拨号）
   表结构：ST_SysParam
           Param_ID    int           IDENTITY 主键
           Param_Code  varchar(20)   NOT NULL
           Param_Name  varchar(100)  NOT NULL
           Param_Value varchar(100)  NOT NULL
   可重复执行：已存在同 Param_Code 的记录则跳过，不覆盖运维已维护的值。
   =================================================================== */

-- 按实际数据库名修改后执行（也可在目标库里直接执行，去掉本行）
-- USE [PsnMgr];
-- GO

SET NOCOUNT ON;
GO

/* 1. 客服电话 */
IF NOT EXISTS (SELECT 1 FROM dbo.ST_SysParam WHERE Param_Code = 'SYS.ServicePhone')
BEGIN
    INSERT INTO dbo.ST_SysParam (Param_Code, Param_Name, Param_Value)
    VALUES ('SYS.ServicePhone', N'客服电话', N'400-888-8888');
END
GO

/* 2. 服务窗口 */
IF NOT EXISTS (SELECT 1 FROM dbo.ST_SysParam WHERE Param_Code = 'SYS.ServiceWindow')
BEGIN
    INSERT INTO dbo.ST_SysParam (Param_Code, Param_Name, Param_Value)
    VALUES ('SYS.ServiceWindow', N'服务窗口', N'行政楼一楼服务大厅');
END
GO

/* 3. 服务时间 */
IF NOT EXISTS (SELECT 1 FROM dbo.ST_SysParam WHERE Param_Code = 'SYS.ServiceTime')
BEGIN
    INSERT INTO dbo.ST_SysParam (Param_Code, Param_Name, Param_Value)
    VALUES ('SYS.ServiceTime', N'服务时间', N'工作日 9:00-18:00');
END
GO

/* 4. 校验：应返回 3 行 */
SELECT Param_ID, Param_Code, Param_Name, Param_Value
FROM dbo.ST_SysParam
WHERE Param_Code IN ('SYS.ServicePhone', 'SYS.ServiceWindow', 'SYS.ServiceTime')
ORDER BY Param_Code;
GO

/* ===================================================================
   后续维护（按需执行，改 Param_Value 即可，前后端无需改代码）
   -------------------------------------------------------------------
   UPDATE dbo.ST_SysParam SET Param_Value = N'0571-88888888'
    WHERE Param_Code = 'SYS.ServicePhone';
   UPDATE dbo.ST_SysParam SET Param_Value = N'行政楼一楼服务大厅 3 号窗口'
    WHERE Param_Code = 'SYS.ServiceWindow';
   UPDATE dbo.ST_SysParam SET Param_Value = N'周一至周五 8:30-17:30'
    WHERE Param_Code = 'SYS.ServiceTime';
   ===================================================================
   说明：Param_Value 为空串时，H5 / 小程序对应一行显示「未配置」，
         不会回落到任何演示数据。
   =================================================================== */
