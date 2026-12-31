select * from st_sysparam where param_code='db_update_version'
go
if exists(select * from syscolumns where id=object_id('ST_Department') and name='Dept_Name')  
	alter table ST_Department alter column Dept_Name varchar(100)
if not exists(select * from syscolumns where id=object_id('ST_Department') and name='Dept_Sort')  
	alter table ST_Department add Dept_Sort int null	
if not exists(select * from syscolumns where id=object_id('ST_Department') and name='Dept_Telphone')
	alter table ST_Department add Dept_Telphone varchar(30) null	
if not exists(select * from syscolumns where id=object_id('ST_Department') and name='Create_Time')  
	alter table ST_Department add Create_Time datetime null	
if NOT exists(select * from syscolumns where id=object_id('ST_SupplyFund') and name='Out_Trade_No')
	ALTER TABLE ST_SupplyFund ADD Out_Trade_No varchar(64) NULL
if NOT exists(select * from syscolumns where id=object_id('ST_SupplyFundHistory') and name='Out_Trade_No')
	ALTER TABLE ST_SupplyFundHistory ADD Out_Trade_No varchar(64) NULL
if NOT exists(select * from syscolumns where id=object_id('XF_WareInWeek') and name='Area_No')--食堂编号
	ALTER TABLE XF_WareInWeek ADD Area_No varchar(12) NULL
if NOT exists(select * from syscolumns where id=object_id('XF_WareInWeek') and name='Order_Copies')--可预订份数
	ALTER TABLE XF_WareInWeek ADD Order_Copies int NULL
go
IF OBJECT_ID('dbo.SK_ScanCode') IS NULL
		CREATE TABLE dbo.SK_ScanCode (
			   ID_Key               bigint IDENTITY,       
			   Moc_No               varchar(8),--扫码终端	   
			   Get_Time             datetime NULL,--扫码/充值时间
			   Person_ID            int NULL,--扫码人
			   Person_No            varchar(32) NULL,--扫码人	   
			   QR_Fund              money null,--(预消费金额) 账户余额（4）+
			   QR_Fund_Free         money null,--免费金额（4）
			   State                int not null default(0), --状态(0：未处理,1:已给消费终端,2:未处理钱退回主帐户)
			   moc_read_time        datetime null,--终端读取时间
			   Remark               varchar(20) NULL,
			   soruce_id_key        bigint,--源ID
			   Consume_TimeLen      float null,
			   open_id              varchar(100),
			   pay_type             int not null default(0),--支付方式（0：帐户余额，1微信支付）
			   pay_state            int null default(0),--支付状态（0：未支付成功,1支付成功）
			   Consume_Mode         int null,--扣费模式(1)/用水模式/计流量/计时计次（不用，从终端机取）
			   Unit_Price           money null,--扣款单位金额4（不用，从终端机取）
			   Unit                 int null,--扣款单位4 （不用，从终端机取）		   
			   Unit_Number          int null,--计费间隔 （不用，从终端机取）
			   QR_Code              varchar(256),--原始二维吗（用不到）
			   PRIMARY KEY (ID_Key ASC)
		)
go
/* ---------- 1. 访客临时卡池 ---------- */
IF OBJECT_ID(N'dbo.WX_VisitorCard', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WX_VisitorCard
    (
        Card_No        varchar(12)  NOT NULL,          -- 临时卡号（写入 MJ_Person.Acs_Card）
        Mj_Person_ID   int          NOT NULL,          -- 该卡对应的门禁人员槽位（MJ_Person.Person_ID）
        State          tinyint      NOT NULL CONSTRAINT DF_WX_VisitorCard_State DEFAULT(0),
                                                       -- 0=空闲 1=占用 2=停用
        Apply_No       varchar(50)  NULL,              -- 当前占用的访客申请单
        Bind_Time      datetime     NULL,
        Release_Time   datetime     NULL,
        Remark         nvarchar(100) NULL,
        CONSTRAINT PK_WX_VisitorCard PRIMARY KEY CLUSTERED (Card_No)
    );
    CREATE INDEX IX_WX_VisitorCard_State ON dbo.WX_VisitorCard (State, Card_No);
END
GO
/* ---------- 2. 访客授权门点（ST_SysParam） ----------
   Param_Value 格式："控制器编号-门编号,控制器编号-门编号"
   例：01-1,01-2 表示控制器 01 的 1 号门、2 号门。
   未配置时：审批只分配卡号、不写门禁授权（卡刷不开门），并在返回里提示。            */
IF NOT EXISTS (SELECT 1 FROM dbo.ST_SysParam WHERE Param_Code = 'VIS.DoorRights')
BEGIN
    INSERT INTO dbo.ST_SysParam (Param_Code, Param_Name, Param_Value)
    VALUES ('VIS.DoorRights', N'访客授权门点（控制器-门，逗号分隔）', N'');
END
GO
/* ---------- 3. 现场登记卡池（示例，按实际卡号/人员槽位修改后执行） ----------
   Mj_Person_ID 必须是 MJ_Person 里专供访客卡使用的固定人员，不能复用员工。
   建议先在 MJ_Person 建 N 个「访客卡槽」人员（User_No 如 VISITOR01..N），再登记到这里。
INSERT INTO dbo.WX_VisitorCard (Card_No, Mj_Person_ID, State, Remark)
VALUES ('10000001', 20001, 0, N'访客卡1号'),
       ('10000002', 20002, 0, N'访客卡2号'),
       ('10000003', 20003, 0, N'访客卡3号');
*/
/*===========================================================
  微信移动端对接扩展脚本（H5服务号 + 微信小程序）
  执行顺序：1、glm_KQ_CalcDaily.sql（或KiMi版）→ 2、update.sql → 本脚本
===========================================================*/
IF OBJECT_ID('WX_RechargeLog') IS NULL
CREATE TABLE WX_RechargeLog(
  ID_KEY bigint identity(1,1) primary key,
  Person_ID int NULL,
  Out_Trade_No varchar(64) NOT NULL,
  Transaction_Id varchar(64) NULL,
  Total_Fee decimal(18,2) NULL,
  Status varchar(20) NULL,                 -- CREATED/SUCCESS/FAILED/NO_CARD/NO_PERSON/CLOSED
  Err_Code varchar(32) NULL, Err_Msg varchar(500) NULL,
  Trade_Type varchar(10) NULL, Channel varchar(10) NULL,   -- JSAPI/MINI/NATIVE ; V3/V2
  Raw_Send nvarchar(max) NULL, Raw_Recv nvarchar(max) NULL,
  Create_Time datetime default getdate(), Update_Time datetime NULL)
GO
IF OBJECT_ID('WX_ApiLog') IS NULL
CREATE TABLE WX_ApiLog(
  ID_KEY bigint identity(1,1) primary key,
  Person_ID int NULL, Api_Url varchar(200), Http_Method varchar(10),
  Request_Body nvarchar(max) NULL, Response_Body nvarchar(max) NULL,
  IP varchar(50) NULL, Elapsed int NULL, Success bit NULL,
  Create_Time datetime default getdate())
GO
IF OBJECT_ID('WX_SmsCode') IS NULL
CREATE TABLE WX_SmsCode(
  ID_KEY bigint identity(1,1) primary key,
  Mobile varchar(20), Code varchar(8), Scene varchar(20),
  Expire_Time datetime, Used bit default 0, Create_Time datetime default getdate())
GO
/* 考勤申诉表（补签走现有 KQ_FillAttend）**/
IF OBJECT_ID('WX_KQ_Appeal') IS NULL
CREATE TABLE WX_KQ_Appeal(
  ID_KEY bigint identity(1,1) primary key,
  Person_ID int NOT NULL,
  Appeal_Date varchar(10),
  Appeal_Type varchar(40),
  Reason varchar(500),
  Status varchar(10) default 'pending',   -- pending/approved/rejected（管理平台审批）
  User_No varchar(20),
  Create_Time datetime default getdate(),
  Update_Time datetime default getdate())
GO
IF OBJECT_ID(N'dbo.WX_KQ_Apply', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WX_KQ_Apply
    (
        ID_KEY        bigint         IDENTITY(1,1) NOT NULL,
        Apply_No      varchar(30)    NOT NULL,          -- 申请号：KQ + yyyyMMddHHmmss + 3位随机
        Person_ID     int            NOT NULL,
        Person_No     varchar(30)    NULL,
        Person_Name   nvarchar(50)   NULL,
        Apply_Type    varchar(10)    NOT NULL,          -- resign / leave / appeal
        -- 补签
        Supply_Date   varchar(10)    NULL,              -- yyyy-MM-dd
        Supply_Time   varchar(5)     NULL,              -- HH:mm
        Supply_Class  smallint       NULL,              -- 1=上班 2=下班
        -- 请假（允许跨天，首尾保留时间）
        Kind_No       varchar(4)     NULL,
        Kind_Name     nvarchar(20)   NULL,
        Leave_Bgn     varchar(20)    NULL,              -- yyyy-MM-dd HH:mm
        Leave_End     varchar(20)    NULL,              -- yyyy-MM-dd HH:mm
        Leave_Hour    float          NULL,              -- 自然小时数（合计）
        Leave_Days    int            NULL,              -- 覆盖天数
        -- 申诉
        Appeal_Date   varchar(10)    NULL,
        Appeal_Type   nvarchar(20)   NULL,              -- 迟到误判 / 早退误判 / 缺卡异常
        Appeal_Time   varchar(5)     NULL,              -- 应为的打卡时刻（回写补签用）
        Reason        nvarchar(200)  NULL,
        Status        tinyint        NOT NULL CONSTRAINT DF_WX_KQ_Apply_Status DEFAULT(0),
        Audit_User    nvarchar(50)   NULL,
        Audit_Time    datetime       NULL,
        Audit_Remark  nvarchar(200)  NULL,
        Target_Table  varchar(20)    NULL,
        Target_Ids    nvarchar(400)  NULL,
        Source        varchar(10)    NULL,              -- h5 / mp / legacy
        Create_Time   datetime       NOT NULL CONSTRAINT DF_WX_KQ_Apply_Create_Time DEFAULT(GETDATE()),
        CONSTRAINT PK_WX_KQ_Apply PRIMARY KEY CLUSTERED (ID_KEY)
    );
    CREATE UNIQUE INDEX UX_WX_KQ_Apply_No ON dbo.WX_KQ_Apply (Apply_No);
    CREATE INDEX IX_WX_KQ_Apply_Person ON dbo.WX_KQ_Apply (Person_ID, Create_Time DESC);
    CREATE INDEX IX_WX_KQ_Apply_Audit ON dbo.WX_KQ_Apply (Status, Apply_Type, Create_Time DESC);
END
GO
/* 消息中心（站内信，业务事件自动推送）*/
IF OBJECT_ID('WX_Message') IS NULL
CREATE TABLE WX_Message(
  ID_KEY bigint identity(1,1) primary key,
  Person_ID int NOT NULL,
  Msg_Type varchar(20),          -- recharge/consumption/order/visitor/attendance/face/system
  Title nvarchar(200),
  Content nvarchar(1000),
  Is_Read bit default 0,
  Create_Time datetime default getdate())
GO
/* ---------- 1. 工单主表 ---------- */
IF OBJECT_ID(N'dbo.WX_Feedback', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WX_Feedback
    (
        ID_KEY        bigint        IDENTITY(1,1) NOT NULL,
        Ticket_No     varchar(30)   NOT NULL,          -- 工单号：GD + yyyyMMddHHmmss + 3位随机
        Person_ID     int           NOT NULL,          -- 提交人（取自登录 token）
        Person_No     varchar(30)   NULL,              -- 工号快照，便于后台按工号检索
        Person_Name   nvarchar(50)  NULL,              -- 姓名快照
        Card_No       varchar(30)   NULL,              -- 卡号快照
        Feed_Type     nvarchar(20)  NOT NULL,          -- 反馈类型：消费/门禁/订餐/访客/考勤/其他问题
        Content       nvarchar(1000) NOT NULL,         -- 问题描述（最短 10 字，服务端校验）
        Contact       nvarchar(100) NOT NULL,          -- 联系方式（手机号/邮箱）
        Image_Count   int           NOT NULL CONSTRAINT DF_WX_Feedback_Image_Count DEFAULT(0),
        Status        tinyint       NOT NULL CONSTRAINT DF_WX_Feedback_Status DEFAULT(0),
                                                       -- 0=待处理 1=处理中 2=已回复 3=已关闭
        Reply_Content nvarchar(1000) NULL,             -- 处理回复
        Reply_User    nvarchar(50)  NULL,              -- 处理人
        Reply_Time    datetime      NULL,
        Source        varchar(10)   NULL,              -- 来源：h5 / mp
        Create_Time   datetime      NOT NULL CONSTRAINT DF_WX_Feedback_Create_Time DEFAULT(GETDATE()),
        CONSTRAINT PK_WX_Feedback PRIMARY KEY CLUSTERED (ID_KEY)
    );
    CREATE UNIQUE INDEX UX_WX_Feedback_TicketNo ON dbo.WX_Feedback (Ticket_No);
    CREATE INDEX IX_WX_Feedback_Person ON dbo.WX_Feedback (Person_ID, Create_Time DESC);
    CREATE INDEX IX_WX_Feedback_Status ON dbo.WX_Feedback (Status, Create_Time DESC);
END
GO
/* ---------- 2. 图片子表 ---------- */
IF OBJECT_ID(N'dbo.WX_FeedbackImage', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WX_FeedbackImage
    (
        ID_KEY       bigint         IDENTITY(1,1) NOT NULL,
        Ticket_No    varchar(30)    NOT NULL,
        Seq          int            NOT NULL,           -- 第几张，从 1 开始
        Content_Type varchar(30)    NULL,               -- image/jpeg、image/png
        Photo        varbinary(max) NOT NULL,
        Create_Time  datetime       NOT NULL CONSTRAINT DF_WX_FeedbackImage_Create_Time DEFAULT(GETDATE()),
        CONSTRAINT PK_WX_FeedbackImage PRIMARY KEY CLUSTERED (ID_KEY)
    );
    CREATE INDEX IX_WX_FeedbackImage_Ticket ON dbo.WX_FeedbackImage (Ticket_No, Seq);
END
GO
/* ST_SysParam 结构：Param_ID int IDENTITY 主键 / Param_Code varchar(20) / Param_Name varchar(100) / Param_Value varchar(100)，均 NOT NULL */
IF NOT EXISTS (SELECT 1 FROM dbo.ST_SysParam WHERE Param_Code = 'SYS.ServicePhone')
    INSERT INTO dbo.ST_SysParam (Param_Code, Param_Name, Param_Value)
    VALUES ('SYS.ServicePhone', N'客服电话', N'400-888-8888');
IF NOT EXISTS (SELECT 1 FROM dbo.ST_SysParam WHERE Param_Code = 'SYS.ServiceWindow')
    INSERT INTO dbo.ST_SysParam (Param_Code, Param_Name, Param_Value)
    VALUES ('SYS.ServiceWindow', N'服务窗口', N'行政楼一楼服务大厅');
IF NOT EXISTS (SELECT 1 FROM dbo.ST_SysParam WHERE Param_Code = 'SYS.ServiceTime')
    INSERT INTO dbo.ST_SysParam (Param_Code, Param_Name, Param_Value)
    VALUES ('SYS.ServiceTime', N'服务时间', N'工作日 9:00-17:00');
GO
/*====================== 0. 辅助标量函数 ======================*/
IF OBJECT_ID('dbo.fnKQ_To24Hour') IS NOT NULL DROP FUNCTION dbo.fnKQ_To24Hour
GO
CREATE FUNCTION dbo.fnKQ_To24Hour(@TimeStr VARCHAR(5), @aDate DATETIME)
RETURNS DATETIME AS            -- fnTo24Hour: 处理跨天时间(24:30=次日00:30)
BEGIN
    DECLARE @r DATETIME, @s VARCHAR(5), @h INT
    SET @s = LTRIM(RTRIM(ISNULL(@TimeStr,'')))
    IF @s='' OR LEN(@s)<4 RETURN NULL
    IF SUBSTRING(@s,1,2) >= '24'
    BEGIN
        SET @h = CAST(SUBSTRING(@s,1,2) AS INT) - 24
        SET @s = RIGHT('0'+CAST(@h AS VARCHAR(2)),2) + SUBSTRING(@s,3,3)
        SET @r = CAST(CONVERT(VARCHAR(10), DATEADD(day,1,@aDate),120) + ' ' + @s AS DATETIME)
    END
    ELSE
        SET @r = CAST(CONVERT(VARCHAR(10), @aDate,120) + ' ' + @s AS DATETIME)
    RETURN @r
END
GO
IF OBJECT_ID('dbo.fnKQ_MinutesBetween') IS NOT NULL DROP FUNCTION dbo.fnKQ_MinutesBetween
GO
CREATE FUNCTION dbo.fnKQ_MinutesBetween(@Now DATETIME, @Then DATETIME)
RETURNS INT AS                 -- fnMinutesBetween: (Now-Then)分钟数,四舍五入,带符号
BEGIN
    DECLARE @s INT, @m INT
    SET @s = DATEDIFF(second, @Then, @Now)
    SET @m = CAST(ROUND(ABS(CAST(@s AS DECIMAL(18,4)))/60.0, 0) AS INT)
    IF @s < 0 SET @m = -@m
    RETURN @m
END
GO
IF OBJECT_ID('dbo.fnKQ_FormatData') IS NOT NULL DROP FUNCTION dbo.fnKQ_FormatData
GO
CREATE FUNCTION dbo.fnKQ_FormatData(@Value DECIMAL(18,4), @MinToHour INT,
                                    @OneHour INT, @HalfHour INT, @Decimals INT)
RETURNS DECIMAL(18,2) AS       -- fnFormatData: 分钟转小时
BEGIN
    DECLARE @r DECIMAL(18,2), @li_Int INT, @li_Dec DECIMAL(18,4)
    IF @MinToHour = 0          -- 参数 mintohour=0: 按1或0.5小时取整
    BEGIN
        SET @li_Int = FLOOR(@Value/60.0)
        SET @li_Dec = @Value - @li_Int*60
        IF @li_Dec >= @OneHour SET @r = @li_Int + 1
        ELSE IF @li_Dec >= @HalfHour SET @r = @li_Int + 0.5
        ELSE SET @r = @li_Int
    END
    ELSE
    BEGIN
        SET @Value = @Value/60.0
        IF @Decimals = 0 SET @r = ROUND(@Value,0)
        ELSE IF @Decimals = 1 SET @r = ROUND(@Value,1)
        ELSE SET @r = ROUND(@Value,2)
    END
    RETURN @r
END
GO
IF OBJECT_ID('dbo.fnKQ_FactWorkHour') IS NOT NULL DROP FUNCTION dbo.fnKQ_FactWorkHour
GO
CREATE FUNCTION dbo.fnKQ_FactWorkHour(@Must DECIMAL(18,4), @Fact DECIMAL(18,4), @Deduct DECIMAL(18,4))
RETURNS DECIMAL(18,4) AS       -- fnGetFactWorkHour: 一天一个段次的实出勤处理
BEGIN
    DECLARE @r DECIMAL(18,4)
    IF @Fact > @Must*0.5
    BEGIN
        IF @Fact < @Must*0.5 + @Deduct + 1 SET @r = @Must*0.5
        ELSE SET @r = @Fact - @Deduct
    END
    ELSE SET @r = @Fact
    RETURN @r
END
GO
IF OBJECT_ID('dbo.fnKQ_ChangeTime') IS NOT NULL DROP FUNCTION dbo.fnKQ_ChangeTime
GO
CREATE FUNCTION dbo.fnKQ_ChangeTime(@BrushDate VARCHAR(10), @BrushTime VARCHAR(8), @aDate VARCHAR(10))
RETURNS VARCHAR(8) AS          -- fn_ChangeTime: 跨天刷卡时间小时+24*n
BEGIN
    DECLARE @d INT, @h INT
    SET @d = DATEDIFF(day, CAST(@aDate AS DATETIME), CAST(@BrushDate AS DATETIME))
    SET @h = CAST(SUBSTRING(@BrushTime,1,2) AS INT) + 24*@d
    RETURN RIGHT('0'+CAST(@h AS VARCHAR(3)),2) + SUBSTRING(@BrushTime,3,LEN(@BrushTime)-2)
END
GO
/*====================== 1. 内部过程: 装载班次段次 (fnSetClassInfo) ======================*/
IF OBJECT_ID('dbo.KQ_pd_SetClassInfo') IS NOT NULL DROP PROC dbo.KQ_pd_SetClassInfo
GO
CREATE PROC dbo.KQ_pd_SetClassInfo @ClassNo VARCHAR(20)
AS                             -- 返回1成功 / 0没有找到班次; 结果写入 #ClassSect、#Ctx
BEGIN
    SET NOCOUNT ON
    DELETE FROM #ClassSect
    INSERT INTO #ClassSect (SectNo,TimeIn,TimeOut,InCard,OutCard,Deduct,Overtime,IncBgnIn,IncEndIn,IncBgnOut,IncEndOut)
    SELECT 1,Sect1_InTime,Sect1_OutTime,Sect1_InCard,Sect1_OutCard,Sect1_Deduct,Sect1_Overtime,
           -ISNULL(Sect1_Ahead,0), c.Late3E, -c.Early3E, ISNULL(Sect1_After,0)
      FROM KQ_Class k CROSS JOIN #Ctx c WHERE k.Class_No=@ClassNo AND c.Id=1
    UNION ALL SELECT 2,Sect2_InTime,Sect2_OutTime,Sect2_InCard,Sect2_OutCard,Sect2_Deduct,Sect2_Overtime,
           -ISNULL(Sect2_Ahead,0), c.Late3E, -c.Early3E, ISNULL(Sect2_After,0)
      FROM KQ_Class k CROSS JOIN #Ctx c WHERE k.Class_No=@ClassNo AND c.Id=1
    UNION ALL SELECT 3,Sect3_InTime,Sect3_OutTime,Sect3_InCard,Sect3_OutCard,Sect3_Deduct,Sect3_Overtime,
           -ISNULL(Sect3_Ahead,0), c.Late3E, -c.Early3E, ISNULL(Sect3_After,0)
      FROM KQ_Class k CROSS JOIN #Ctx c WHERE k.Class_No=@ClassNo AND c.Id=1
    UNION ALL SELECT 4,Sect4_InTime,Sect4_OutTime,Sect4_InCard,Sect4_OutCard,Sect4_Deduct,Sect4_Overtime,
           -ISNULL(Sect4_Ahead,0), c.Late3E, -c.Early3E, ISNULL(Sect4_After,0)
      FROM KQ_Class k CROSS JOIN #Ctx c WHERE k.Class_No=@ClassNo AND c.Id=1
    UNION ALL SELECT 5,Sect5_InTime,Sect5_OutTime,Sect5_InCard,Sect5_OutCard,Sect5_Deduct,Sect5_Overtime,
           -ISNULL(Sect5_Ahead,0), c.Late3E, -c.Early3E, ISNULL(Sect5_After,0)
      FROM KQ_Class k CROSS JOIN #Ctx c WHERE k.Class_No=@ClassNo AND c.Id=1
    IF NOT EXISTS(SELECT 1 FROM #ClassSect) RETURN 0          -- 没有找到班次
    UPDATE #Ctx SET ClassNo=@ClassNo,
           ClassName=(SELECT Class_Name FROM KQ_Class WHERE Class_No=@ClassNo),
           ClassData=ISNULL(STUFF((SELECT ','+LTRIM(RTRIM(TimeIn))+'-'+LTRIM(RTRIM(TimeOut))
                                     FROM #ClassSect WHERE TimeIn<>'' AND TimeOut<>'' ORDER BY SectNo
                                     FOR XML PATH('')),1,1,''),'')
     WHERE Id=1
    RETURN 1
END
GO
/*====================== 2. 内部过程: 初始化日报变量 (fnInitDailyInfo) ======================*/
IF OBJECT_ID('dbo.KQ_pd_InitDailyInfo') IS NOT NULL DROP PROC dbo.KQ_pd_InitDailyInfo
GO
CREATE PROC dbo.KQ_pd_InitDailyInfo AS
BEGIN
    UPDATE #Ctx SET MustWork=0, FactWork=0, OvertimeHour=0, OvertimeClass='',
           LateMinute=0, LateData='', EarlyMinute=0, EarlyData='',
           Reason='', AbsentWork=0, LeaveHour=0, LeaveData='', LeaveName='', OverAbsent=0,
           Sect1Must=0, Sect1Fact=0, Sect1LateMinute=0, Sect1EarlyMinute=0,
           Sect1LateData='', Sect1EarlyData=''
     WHERE Id=1
END
GO
/*====================== 3. 内部过程: 班次匹配刷卡 + 自动补卡 ======================
   对应 fnMatchBrushCard / fnMatchBrushInCard / fnMathcBrushOutCard / fnAutoFillCard
=======================================================================================*/
IF OBJECT_ID('dbo.KQ_pd_MatchClassSect') IS NOT NULL DROP PROC dbo.KQ_pd_MatchClassSect
GO
CREATE PROC dbo.KQ_pd_MatchClassSect @CurDateDT DATETIME
AS
BEGIN
    SET NOCOUNT ON
    DECLARE @Mode INT, @OvertimeBig INT, @Late3E INT, @OutAddMinute INT,
            @SectNo INT, @RangeSect INT, @WriteSect INT,
            @RInBgn DATETIME, @RInEnd DATETIME, @ROutBgn DATETIME, @ROutEnd DATETIME,
            @InTime DATETIME, @OutTime DATETIME, @InCard INT, @OutCard INT, @Overtime BIT,
            @RInCard INT, @RInFact DATETIME,
            @i INT, @MaxIdx INT, @BrushDT DATETIME, @DataFlag INT, @li_Minute INT,
            @ld_OutTime DATETIME, @CardState INT, @j INT,
            @sOutTime DATETIME, @sOutFact DATETIME, @sInTime DATETIME, @sInFact DATETIME,
            @sInCard INT, @sOutCard INT
    SELECT @Mode=Worktime_Mode, @OvertimeBig=OvertimeBig, @Late3E=Late3E, @OutAddMinute=OutAddMinute
      FROM #Ctx WHERE Id=1
    SELECT @MaxIdx=ISNULL(MAX(Card_Index),0) FROM #PersonCard
    /*---- 1.计算各段实际时间与有效范围 ----*/
    UPDATE #ClassSect SET InTimeDT=dbo.fnKQ_To24Hour(TimeIn,@CurDateDT),
                          OutTimeDT=dbo.fnKQ_To24Hour(TimeOut,@CurDateDT)
    UPDATE #ClassSect SET InTimeBgn=DATEADD(minute,IncBgnIn,InTimeDT),
                          InTimeEnd=DATEADD(minute,IncEndIn,InTimeDT),
                          OutTimeBgn=DATEADD(minute,IncBgnOut,OutTimeDT),
                          OutTimeEnd=DATEADD(minute,IncEndOut,OutTimeDT)
     WHERE InTimeDT IS NOT NULL AND OutTimeDT IS NOT NULL
    UPDATE #ClassSect SET InTimeEnd=DATEADD(minute,-@OvertimeBig,OutTimeDT)   -- 2009-09-23 加班段范围最大化
     WHERE Overtime=1 AND InTimeDT IS NOT NULL AND OutTimeDT IS NOT NULL
    UPDATE cs SET cs.InTimeEnd=cs.OutTimeBgn
      FROM #ClassSect cs
     WHERE cs.InTimeEnd IS NOT NULL AND cs.OutTimeBgn IS NOT NULL AND cs.OutTimeBgn>cs.InTimeEnd
    /*---- 2.逐段匹配上下班刷卡 ----*/
    SET @SectNo=1
    WHILE @SectNo<=5
    BEGIN
        SELECT @InTime=InTimeDT, @OutTime=OutTimeDT FROM #ClassSect WHERE SectNo=@SectNo
        IF (@InTime IS NULL OR @OutTime IS NULL) AND @Mode<>3 BREAK      -- 段次时间为空退出
        SET @RangeSect = CASE WHEN @Mode=3 THEN 1 ELSE @SectNo END       -- "只算刷卡时间"用第1段范围
        SELECT @RInBgn=InTimeBgn, @RInEnd=InTimeEnd, @ROutBgn=OutTimeBgn, @ROutEnd=OutTimeEnd,
               @InTime=InTimeDT, @OutTime=OutTimeDT, @InCard=InCard, @OutCard=OutCard, @Overtime=Overtime
          FROM #ClassSect WHERE SectNo=@RangeSect
        SET @WriteSect=@SectNo
        IF @Mode<>4 AND @RInBgn IS NOT NULL AND @ROutEnd IS NOT NULL
        BEGIN
            /*======== 匹配上班刷卡 fnMatchBrushInCard ========*/
            IF @Mode=3 OR @InCard<>0
            BEGIN
                SELECT @i=RecIndex+1 FROM #Ctx WHERE Id=1
                WHILE @i<=@MaxIdx
                BEGIN
                    SELECT @BrushDT=Brush_TimeDT, @DataFlag=ISNULL(Data_Flag,0)
                      FROM #PersonCard WHERE Card_Index=@i
                    IF @DataFlag NOT IN (12,14)                          -- 排除门禁等记录
                    BEGIN
                        IF @Mode=3 AND @BrushDT BETWEEN @RInBgn AND @ROutEnd
                        BEGIN
                            UPDATE #ClassSect SET InFact=@BrushDT WHERE SectNo=@WriteSect
                            SET @i=@i+1 BREAK
                        END
                        IF @BrushDT BETWEEN @RInBgn AND @RInEnd
                        BEGIN
                            SET @li_Minute=dbo.fnKQ_MinutesBetween(@BrushDT,@InTime)
                            IF NOT (@WriteSect<>1 AND @Overtime=1 AND @InCard=2 AND @li_Minute>=@OvertimeBig)
                            BEGIN
                                IF @InCard=1 OR (@InCard=2 AND @li_Minute<=@Late3E)
                                BEGIN
                                    UPDATE #ClassSect SET InFact=@BrushDT WHERE SectNo=@WriteSect
                                    SET @i=@i+1
                                END
                                BREAK
                            END
                            BREAK                                        -- 可能是加班段的下班卡
                        END
                    END
                    IF @BrushDT>=@ROutBgn BREAK                          -- 可能是下班刷卡
                    SET @i=@i+1
                END
                UPDATE #Ctx SET RecIndex=@i-1 WHERE Id=1
            END
            /*======== 匹配下班刷卡 fnMathcBrushOutCard ========*/
            IF @Mode=3 OR @OutCard<>0
            BEGIN
                SET @ld_OutTime=NULL
                SELECT @i=RecIndex+1 FROM #Ctx WHERE Id=1
                WHILE @i<=@MaxIdx
                BEGIN
                    SELECT @BrushDT=Brush_TimeDT FROM #PersonCard WHERE Card_Index=@i
                    IF @Mode=3 AND @BrushDT BETWEEN @RInBgn AND @ROutEnd
                    BEGIN
                        UPDATE #ClassSect SET OutFact=@BrushDT WHERE SectNo=@WriteSect
                        SET @i=@i+1 BREAK
                    END
                    IF @BrushDT>@ROutEnd BREAK
                    IF @Overtime=0                                       -- 正常段
                    BEGIN
                        IF @BrushDT>=@OutTime
                        BEGIN   -- 取最近一笔, 后一笔优先 vOutAddMinute 分钟
                            IF (@ld_OutTime IS NULL OR @ld_OutTime<@ROutBgn)
                               OR (dbo.fnKQ_MinutesBetween(@OutTime,@ld_OutTime)
                                   >= dbo.fnKQ_MinutesBetween(@BrushDT,@OutTime)-@OutAddMinute)
                            BEGIN SET @ld_OutTime=@BrushDT SET @i=@i+1 END
                            BREAK
                        END
                        ELSE
                        BEGIN   -- 与原程序一致(见2013-08-08注释处逻辑)
                            SET @li_Minute=dbo.fnKQ_MinutesBetween(@BrushDT,@InTime)
                            IF @li_Minute>@Late3E SET @ld_OutTime=@BrushDT
                        END
                    END
                    ELSE                                                 -- 加班段
                    BEGIN
                        SET @li_Minute=dbo.fnKQ_MinutesBetween(@BrushDT,@InTime)
                        IF @li_Minute>0
                        BEGIN
                            SET @ld_OutTime=@BrushDT
                            IF @li_Minute>=@OvertimeBig BEGIN SET @i=@i+1 BREAK END
                        END
                    END
                    SET @i=@i+1
                END
                /* 只有打下班卡没有打上班卡的处理 */
                SELECT @RInCard=InCard, @RInFact=InFact FROM #ClassSect WHERE SectNo=@RangeSect
                IF @ld_OutTime IS NOT NULL
                BEGIN
                    IF @Overtime=1 AND @RInCard=1 AND @RInFact IS NULL
                    BEGIN IF @i>1 SET @i=@i-1 END
                    ELSE UPDATE #ClassSect SET OutFact=@ld_OutTime WHERE SectNo=@WriteSect
                END
                UPDATE #Ctx SET RecIndex=@i-1 WHERE Id=1
            END
        END
        SET @SectNo=@SectNo+1
    END
    /*---- 3.自动补卡 fnAutoFillCard (从第5段往前) ----*/
    IF @Mode<>4
    BEGIN
        SET @CardState=0                -- 0无卡 1有上班卡 2有下班卡
        SET @SectNo=5
        WHILE @SectNo>=1
        BEGIN
            SELECT @sOutTime=OutTimeDT, @sOutFact=OutFact, @sInTime=InTimeDT, @sInFact=InFact,
                   @sInCard=InCard, @sOutCard=OutCard
              FROM #ClassSect WHERE SectNo=@SectNo
            /* 自动补下班卡 */
            IF @sOutTime IS NOT NULL
            BEGIN
                IF @sOutFact IS NOT NULL SET @CardState=2
                ELSE IF @sOutCard=0
                BEGIN
                    IF (@sInCard=0) OR (@sInFact IS NOT NULL) OR (@CardState>0)
                    BEGIN UPDATE #ClassSect SET OutFact=@sOutTime WHERE SectNo=@SectNo SET @CardState=2 END
                END
                ELSE IF @sOutCard=2 AND @CardState>0
                BEGIN
                    SET @j=@SectNo
                    WHILE @j>=1
                    BEGIN
                        IF EXISTS(SELECT 1 FROM #ClassSect WHERE SectNo=@j AND InFact IS NOT NULL)
                           OR (@j>1 AND EXISTS(SELECT 1 FROM #ClassSect WHERE SectNo=@j-1 AND OutFact IS NOT NULL))
                        BEGIN UPDATE #ClassSect SET OutFact=@sOutTime WHERE SectNo=@SectNo BREAK END
                        SET @j=@j-1
                    END
                END
            END
            /* 自动补上班卡 */
            IF @sInTime IS NOT NULL
            BEGIN
                IF @sInFact IS NOT NULL SET @CardState=1
                ELSE IF @sInCard<>1
                   AND EXISTS(SELECT 1 FROM #ClassSect WHERE SectNo=@SectNo AND OutFact IS NOT NULL)
                BEGIN UPDATE #ClassSect SET InFact=@sInTime WHERE SectNo=@SectNo SET @CardState=1 END
            END
            SET @SectNo=@SectNo-1
        END
    END
END
GO
/*====================== 4. 内部过程: 休息处理 (fnDealWithRestMode) ======================*/
IF OBJECT_ID('dbo.KQ_pd_RestOneDay') IS NOT NULL DROP PROC dbo.KQ_pd_RestOneDay
GO
CREATE PROC dbo.KQ_pd_RestOneDay @CurDate VARCHAR(10)      -- fnRestOneDay: 休息整天
AS
BEGIN
    DECLARE @v DECIMAL(12,2), @TxtFillClass NVARCHAR(10)
    SELECT @TxtFillClass=TxtFillClass FROM #Ctx WHERE Id=1
    IF EXISTS(SELECT 1 FROM #AdjRest WHERE Adjust_Date=@CurDate AND Adjust_Class=1)   -- 有补班记录
    BEGIN
        SELECT @v=ISNULL(Adjust_Hour,0) FROM #AdjRest WHERE Adjust_Date=@CurDate AND Adjust_Class=1
        IF @v<>0
        BEGIN
            UPDATE #Ctx SET OvertimeHour=CASE WHEN FactWork>@v*60 THEN OvertimeHour+FactWork-@v*60 ELSE OvertimeHour END,
                   FactWork=CASE WHEN FactWork>@v*60 THEN @v*60 ELSE FactWork END,
                   MustWork=@v*60, OvertimeClass='X' WHERE Id=1
        END
        ELSE UPDATE #Ctx SET OvertimeClass='P' WHERE Id=1
        UPDATE #Ctx SET Reason=Reason+N','+@TxtFillClass WHERE Id=1
    END
    ELSE
        UPDATE #Ctx SET OvertimeHour=OvertimeHour+FactWork, OvertimeClass='X', MustWork=0, FactWork=0,
               EarlyMinute=0, LateMinute=0, LateData='', EarlyData='', AbsentWork=0 WHERE Id=1
END
GO
IF OBJECT_ID('dbo.KQ_pd_RestHalfDay') IS NOT NULL DROP PROC dbo.KQ_pd_RestHalfDay
GO
CREATE PROC dbo.KQ_pd_RestHalfDay @CurDate VARCHAR(10)     -- fnRestHalfDay: 休息半天
AS
BEGIN
    DECLARE @v DECIMAL(12,2), @TxtFillClass NVARCHAR(10),
            @Sect1Must DECIMAL(12,2), @Sect1Fact DECIMAL(12,2), @Must DECIMAL(12,2)
    SELECT @TxtFillClass=TxtFillClass, @Sect1Must=Sect1Must, @Sect1Fact=Sect1Fact FROM #Ctx WHERE Id=1
    IF EXISTS(SELECT 1 FROM #AdjRest WHERE Adjust_Date=@CurDate AND Adjust_Class=1)
    BEGIN
        SELECT @v=ISNULL(Adjust_Hour,0) FROM #AdjRest WHERE Adjust_Date=@CurDate AND Adjust_Class=1
        IF @v<>0
        BEGIN
            SET @Must=@Sect1Must+@v*60
            UPDATE #Ctx SET OvertimeHour=CASE WHEN FactWork>@Must THEN OvertimeHour+FactWork-@Must ELSE OvertimeHour END,
                   FactWork=CASE WHEN FactWork>@Must THEN @Must ELSE FactWork END,
                   MustWork=@Must, OvertimeClass='X' WHERE Id=1
        END
        ELSE UPDATE #Ctx SET OvertimeClass='P' WHERE Id=1
        UPDATE #Ctx SET Reason=Reason+N','+@TxtFillClass WHERE Id=1
    END
    ELSE
    BEGIN
        UPDATE #Ctx SET MustWork=@Sect1Must WHERE Id=1
        UPDATE #Ctx SET OvertimeHour=OvertimeHour+(FactWork-@Sect1Fact), FactWork=@Sect1Fact
         WHERE Id=1 AND FactWork>@Sect1Must                -- 注: 与原程序一致, 此处用 Sect1Fact
    END
    UPDATE #Ctx SET LateMinute=Sect1LateMinute, EarlyMinute=Sect1EarlyMinute,
           LateData=Sect1LateData, EarlyData=Sect1EarlyData WHERE Id=1
END
GO
IF OBJECT_ID('dbo.KQ_pd_DealRestMode') IS NOT NULL DROP PROC dbo.KQ_pd_DealRestMode
GO
CREATE PROC dbo.KQ_pd_DealRestMode @CurDate VARCHAR(10), @CurDateDT DATETIME
AS
BEGIN
    DECLARE @RestMode INT, @RestDays VARCHAR(60), @OTMode INT, @TxtFillClass NVARCHAR(10),
            @HolidayName NVARCHAR(50), @isHoliday INT, @OfWeek VARCHAR(1), @DayNo VARCHAR(2), @p INT
    SELECT @RestMode=ISNULL(Rest_Mode,0), @RestDays=ISNULL(Rest_Days,''), @OTMode=Overtime_Mode,
           @TxtFillClass=TxtFillClass FROM #Ctx WHERE Id=1
    /* 法定假日判断 (KQ_Holiday.Holiday_Date 存 MM-DD) */
    SET @isHoliday=0
    SELECT @HolidayName=Holiday_Name FROM KQ_Holiday WHERE Holiday_Date=SUBSTRING(@CurDate,6,5)
    IF @HolidayName IS NOT NULL
    BEGIN
        SET @isHoliday=1
        IF NOT EXISTS(SELECT 1 FROM #AdjRest WHERE Adjust_Date=@CurDate AND Adjust_Class=1)
        BEGIN
            UPDATE #Ctx SET OvertimeHour=OvertimeHour+FactWork, OvertimeClass='J', MustWork=0, FactWork=0,
                   EarlyMinute=0, LateMinute=0, LateData='', EarlyData='', AbsentWork=0 WHERE Id=1
            UPDATE #Ctx SET Reason=Reason+N','+@HolidayName WHERE Id=1
            RETURN
        END
    END
    /* 是否休息日 (1=按星期, 2=按日期; 带.5表示半天) */
    SET @OfWeek=CAST((DATEPART(weekday,@CurDateDT)+@@DATEFIRST-2)%7+1 AS VARCHAR(1))   -- 周一=1..周日=7
    SET @DayNo=SUBSTRING(@CurDate,9,2)
    SET @p=CHARINDEX(@OfWeek,@RestDays)
    IF (@RestMode=1 AND @p>0 AND (@p=1 OR SUBSTRING(@RestDays,@p-1,1)<>'.'))
       OR (@RestMode=2 AND CHARINDEX(@DayNo,@RestDays)>0)
       OR @isHoliday=1
    BEGIN
        IF @isHoliday=1
        BEGIN
            EXEC dbo.KQ_pd_RestOneDay @CurDate
            UPDATE #Ctx SET OvertimeClass='J' WHERE Id=1
        END
        ELSE
        BEGIN
            UPDATE #Ctx SET OvertimeClass='X' WHERE Id=1
            IF @RestMode=1 AND @p>0 AND SUBSTRING(@RestDays,@p+1,1)='.'
                 EXEC dbo.KQ_pd_RestHalfDay @CurDate
            ELSE EXEC dbo.KQ_pd_RestOneDay @CurDate
        END
        IF @OTMode=4 UPDATE #Ctx SET OvertimeHour=0 WHERE Id=1          -- 休息日不加班
    END
    ELSE UPDATE #Ctx SET OvertimeClass='P' WHERE Id=1                   -- 平时加班
END
GO
/*====================== 5. 内部过程: 请假处理 (fnDealWithLeaveData) ======================*/
IF OBJECT_ID('dbo.KQ_pd_DealLeaveData') IS NOT NULL DROP PROC dbo.KQ_pd_DealLeaveData
GO
CREATE PROC dbo.KQ_pd_DealLeaveData @CurDate VARCHAR(10)
AS
BEGIN
    DECLARE @Kind_No VARCHAR(20), @Kind_Name NVARCHAR(50), @Leave_Hour DECIMAL(12,2),
            @is_Deduct BIT, @is_OutLeave BIT,
            @li_Value DECIMAL(12,2), @li_Value0 DECIMAL(12,2), @Valuex DECIMAL(12,2),
            @Must DECIMAL(12,2), @Fact DECIMAL(12,2), @Absent DECIMAL(12,2), @Over DECIMAL(12,2),
            @LeaveHour DECIMAL(12,2), @LeaveData VARCHAR(200), @LeaveName NVARCHAR(200),
            @LateMinute INT, @EarlyMinute INT, @LeaveDatum INT, @IsDeductLE INT
    SELECT @LeaveDatum=LeaveDatum, @IsDeductLE=IsDeductLE FROM #Ctx WHERE Id=1
    DECLARE cur_Leave CURSOR LOCAL FAST_FORWARD FOR
        SELECT Kind_No, Kind_Name, Leave_Hour, Is_Deduct, IsOutLeave
          FROM #Leave WHERE Leave_Date=@CurDate
    OPEN cur_Leave
    FETCH NEXT FROM cur_Leave INTO @Kind_No,@Kind_Name,@Leave_Hour,@is_Deduct,@is_OutLeave
    WHILE @@FETCH_STATUS=0
    BEGIN
        SELECT @Must=MustWork, @Fact=FactWork, @Absent=AbsentWork, @Over=OverAbsent,
               @LeaveHour=LeaveHour, @LeaveData=LeaveData, @LeaveName=LeaveName,
               @LateMinute=LateMinute, @EarlyMinute=EarlyMinute FROM #Ctx WHERE Id=1
        SET @li_Value=@Leave_Hour
        IF @li_Value=0 SET @li_Value=@Must               -- 请假小时=0 视为请假整天
        SET @li_Value0=@li_Value
        IF @Absent>0
        BEGIN
            IF @Over>0                                   -- 优先抵扣未加班旷工
            BEGIN
                IF @li_Value>=@Over
                BEGIN SET @li_Value=@li_Value-@Over SET @Absent=@Absent-@Over SET @Over=0 END
                ELSE BEGIN SET @Absent=@Absent-@li_Value SET @Over=@Over-@li_Value SET @li_Value=0 END
            END
            IF @li_Value>0
            BEGIN
                IF @li_Value>@Absent AND @LeaveDatum=0
                BEGIN SET @li_Value=@Absent SET @li_Value0=@li_Value END
                IF @is_Deduct=1
                BEGIN
                    IF @is_OutLeave=1 SET @Fact=@Fact-@li_Value
                    ELSE SET @Absent=@Absent-@li_Value
                END
                ELSE IF @is_OutLeave=0
                BEGIN SET @Absent=@Absent-@li_Value SET @Fact=@Fact+@li_Value END
                /* fnLeaveOutLateEarly(-Absent): 请假抵扣早退迟到 */
                IF @Absent<=0 AND @IsDeductLE=1
                   AND ((@EarlyMinute+@Absent*60>=0) OR (ABS(@LateMinute+@EarlyMinute+@Absent*60)<=60))
                BEGIN
                    SET @Valuex=FLOOR(ABS(@Absent)*60)
                    SET @Fact=@Fact-CAST(ROUND((@LateMinute+@EarlyMinute)/60.0,1) AS DECIMAL(12,2))
                    IF @LateMinute>0 AND @Valuex>0
                    BEGIN
                        SET @LateMinute=@LateMinute-@Valuex
                        IF @LateMinute<0 BEGIN SET @Valuex=-@LateMinute SET @LateMinute=0 END ELSE SET @Valuex=0
                    END
                    IF @EarlyMinute>0 AND @Valuex>0
                    BEGIN
                        SET @EarlyMinute=@EarlyMinute-@Valuex
                        IF @EarlyMinute<0 BEGIN SET @Valuex=-@EarlyMinute SET @EarlyMinute=0 END ELSE SET @Valuex=0
                    END
                    IF @Valuex>0 SET @Absent=-CAST(ROUND(@Valuex/60.0,1) AS DECIMAL(12,2))
                    ELSE SET @Absent=0
                END
                IF @Absent<0 AND @LeaveDatum=1 SET @Fact=@Fact+@Absent
            END
        END
        ELSE
        BEGIN
            IF @IsDeductLE=1                             -- fnLeaveOutLateEarly(li_Value)
            BEGIN
                SET @Valuex=FLOOR(@li_Value*60)
                SET @Fact=@Fact-CAST(ROUND((@LateMinute+@EarlyMinute)/60.0,1) AS DECIMAL(12,2))
                IF @LateMinute>0 AND @Valuex>0
                BEGIN
                    SET @LateMinute=@LateMinute-@Valuex
                    IF @LateMinute<0 BEGIN SET @Valuex=-@LateMinute SET @LateMinute=0 END ELSE SET @Valuex=0
                END
                IF @EarlyMinute>0 AND @Valuex>0
                BEGIN
                    SET @EarlyMinute=@EarlyMinute-@Valuex
                    IF @EarlyMinute<0 BEGIN SET @Valuex=-@EarlyMinute SET @EarlyMinute=0 END ELSE SET @Valuex=0
                END
                IF @Valuex>0 SET @Absent=-CAST(ROUND(@Valuex/60.0,1) AS DECIMAL(12,2))
                ELSE SET @Absent=0
            END
            IF @is_Deduct=1 SET @Fact=@Fact-@li_Value
        END
        IF @Absent<0 SET @Absent=0                       -- 与原程序一致
        IF @Over<0 SET @Over=0
        IF @Fact>@Must SET @Fact=@Must
        SET @LeaveHour=@LeaveHour+@li_Value0
        SET @LeaveData=@LeaveData+@Kind_No+'/'+CAST(@li_Value0 AS VARCHAR(20))+','
        SET @LeaveName=@LeaveName+@Kind_Name+','
        UPDATE #Ctx SET MustWork=@Must, FactWork=@Fact, AbsentWork=@Absent, OverAbsent=@Over,
               LateMinute=@LateMinute, EarlyMinute=@EarlyMinute,
               LeaveHour=@LeaveHour, LeaveData=@LeaveData, LeaveName=@LeaveName WHERE Id=1
        FETCH NEXT FROM cur_Leave INTO @Kind_No,@Kind_Name,@Leave_Hour,@is_Deduct,@is_OutLeave
    END
    CLOSE cur_Leave DEALLOCATE cur_Leave
END
GO
/*====================== 6. 内部过程: 其它异常 (fnCalcOtherException) ======================*/
IF OBJECT_ID('dbo.KQ_pd_DealOtherException') IS NOT NULL DROP PROC dbo.KQ_pd_DealOtherException
GO
CREATE PROC dbo.KQ_pd_DealOtherException @CurDate VARCHAR(10)
AS
BEGIN
    DECLARE @v DECIMAL(12,2), @minOT DECIMAL(12,2), @OTMode INT, @OvertimeDatum INT,
            @TxtFillAttend NVARCHAR(10), @TxtAdjustRest NVARCHAR(10)
    SELECT @OTMode=Overtime_Mode, @OvertimeDatum=OvertimeDatum,
           @TxtFillAttend=TxtFillAttend, @TxtAdjustRest=TxtAdjustRest FROM #Ctx WHERE Id=1
    /*1.补出勤*/
    IF (SELECT AbsentWork FROM #Ctx WHERE Id=1)>0
       AND EXISTS(SELECT 1 FROM #FillAttend WHERE Fill_Date=@CurDate AND Fill_Class=0)
    BEGIN
        SELECT TOP 1 @v=ISNULL(Fill_Hour,0) FROM #FillAttend WHERE Fill_Date=@CurDate AND Fill_Class=0
        UPDATE #Ctx SET FactWork=CASE WHEN FactWork+@v>MustWork THEN MustWork ELSE FactWork+@v END,
               AbsentWork=AbsentWork-@v, Reason=Reason+N','+@TxtFillAttend WHERE Id=1
    END
    /*2.调休*/
    IF EXISTS(SELECT 1 FROM #AdjRest WHERE Adjust_Date=@CurDate AND Adjust_Class=0)
    BEGIN
        SELECT TOP 1 @v=ISNULL(Adjust_Hour,0) FROM #AdjRest WHERE Adjust_Date=@CurDate AND Adjust_Class=0
        IF @v=0 OR @v>=(SELECT MustWork FROM #Ctx WHERE Id=1)             -- 调休整天
        BEGIN
            UPDATE #Ctx SET OvertimeHour=OvertimeHour+FactWork, OvertimeClass='X', MustWork=0, FactWork=0,
                   EarlyMinute=0, LateMinute=0, LateData='', EarlyData='', AbsentWork=0 WHERE Id=1
            IF @OTMode=4 UPDATE #Ctx SET OvertimeHour=0 WHERE Id=1
        END
        ELSE                                                             -- 调休几个小时
        BEGIN
            UPDATE #Ctx SET MustWork=MustWork-@v WHERE Id=1
            UPDATE #Ctx SET MustWork=0, OvertimeClass='X' WHERE Id=1 AND MustWork<=0
            UPDATE #Ctx SET
                   OvertimeHour=CASE WHEN FactWork>MustWork THEN CASE WHEN @OTMode<4 THEN OvertimeHour+FactWork-MustWork ELSE 0 END ELSE OvertimeHour END,
                   FactWork=CASE WHEN FactWork>MustWork THEN MustWork ELSE FactWork END,
                   AbsentWork=AbsentWork-@v WHERE Id=1
        END
        UPDATE #Ctx SET Reason=Reason+N','+@TxtAdjustRest WHERE Id=1
    END
    /*3.加班条 (加班以加班条为准 或 加班方式=必须申请)*/
    IF @OvertimeDatum=1 OR @OTMode=6
    BEGIN
        IF EXISTS(SELECT 1 FROM #OverTime WHERE Over_Date=@CurDate)
        BEGIN
            SELECT TOP 1 @minOT=Over_Hour FROM #OverTime WHERE Over_Date=@CurDate
            UPDATE #Ctx SET OvertimeHour=CASE WHEN OvertimeHour<@minOT THEN OvertimeHour ELSE @minOT END WHERE Id=1
        END
        ELSE UPDATE #Ctx SET OvertimeHour=0 WHERE Id=1
    END
    /*4.补加班*/
    IF EXISTS(SELECT 1 FROM #FillAttend WHERE Fill_Date=@CurDate AND Fill_Class=1)
    BEGIN
        SELECT TOP 1 @v=ISNULL(Fill_Hour,0) FROM #FillAttend WHERE Fill_Date=@CurDate AND Fill_Class=1
        UPDATE #Ctx SET OvertimeHour=OvertimeHour+@v WHERE Id=1
    END
    /*应出勤=0 且 加班>0 且 平时 → 休息日加班*/
    UPDATE #Ctx SET OvertimeClass='X' WHERE Id=1 AND MustWork=0 AND OvertimeHour>0 AND OvertimeClass='P'
END
GO
/*====================== 7. 内部过程: 灵活班次评分 (fnCalcClassScore) ======================*/
IF OBJECT_ID('dbo.KQ_pd_CalcClassScore') IS NOT NULL DROP PROC dbo.KQ_pd_CalcClassScore
GO
CREATE PROC dbo.KQ_pd_CalcClassScore @ClassNo VARCHAR(20), @PriorClassNo VARCHAR(20),
                                     @Score DECIMAL(12,2) OUTPUT
AS
BEGIN
    DECLARE @Vaild INT, @Must INT, @li_Minute DECIMAL(12,4), @Done INT,
            @InTime DATETIME, @OutTime DATETIME, @InFact DATETIME, @OutFact DATETIME,
            @InCard INT, @OutCard INT, @Overtime BIT, @ClassName NVARCHAR(50)
    SELECT @Vaild=0, @Must=0, @Score=0, @Done=0
    DECLARE cur_S CURSOR LOCAL FAST_FORWARD FOR
        SELECT InTimeDT, OutTimeDT, InFact, OutFact, InCard, OutCard, Overtime
          FROM #ClassSect WHERE InTimeDT IS NOT NULL ORDER BY SectNo
    OPEN cur_S
    FETCH NEXT FROM cur_S INTO @InTime,@OutTime,@InFact,@OutFact,@InCard,@OutCard,@Overtime
    WHILE @@FETCH_STATUS=0 AND @Done=0
    BEGIN
        /*---- 上班得分 fnCalcInScore ----*/
        SET @Must=@Must+1
        IF @InFact IS NOT NULL
        BEGIN
            SET @Score=@Score+10 SET @Vaild=@Vaild+1
            IF @InCard=1 SET @Score=@Score-2
            ELSE IF @InCard=2 AND @InFact=@InTime SET @Score=@Score-1
            SET @li_Minute=dbo.fnKQ_MinutesBetween(@InFact,@InTime)
            IF @li_Minute>0
            BEGIN
                IF @Overtime=1 AND @li_Minute>90 SET @Score=@Score-6
                IF @li_Minute>10 AND @li_Minute<=60
                BEGIN
                    SET @Vaild=@Vaild-1
                    IF @li_Minute<=20 SET @li_Minute=-(@li_Minute/10.0)
                    ELSE SET @li_Minute=-(@li_Minute/15.0)
                END
                ELSE SET @li_Minute=-1
                SET @Score=@Score+@li_Minute
            END
        END
        IF @OutTime IS NULL SET @Done=1
        ELSE
        BEGIN
            /*---- 下班得分 fnCalcOutScore ----*/
            SET @Must=@Must+1
            IF @OutFact IS NOT NULL
            BEGIN
                SET @Score=@Score+8 SET @Vaild=@Vaild+1
                IF @OutCard=1 SET @Score=@Score-2
                ELSE IF @OutCard=2 AND @OutFact=@OutTime SET @Score=@Score-1  -- 原程序此处比较写错, 按准点扣分处理
                SET @li_Minute=dbo.fnKQ_MinutesBetween(@OutTime,@OutFact)
                IF @li_Minute>0
                BEGIN
                    IF @li_Minute>10 SET @Vaild=@Vaild-1
                    IF @li_Minute>5 AND @li_Minute<=30
                    BEGIN
                        IF @li_Minute<=10 SET @li_Minute=-(@li_Minute/5.0)
                        ELSE SET @li_Minute=-(@li_Minute/10.0)
                    END
                    ELSE SET @li_Minute=-1
                    SET @Score=@Score+@li_Minute
                END
            END
            FETCH NEXT FROM cur_S INTO @InTime,@OutTime,@InFact,@OutFact,@InCard,@OutCard,@Overtime
        END
    END
    CLOSE cur_S DEALLOCATE cur_S
    IF @Must>0 SET @Score=@Score+(@Vaild*1.0/@Must)*5          -- 合法刷卡得分
    IF @ClassNo=@PriorClassNo SET @Score=@Score+2              -- 与前一天同班
    SET @Score=ROUND(@Score,2)
    SELECT @ClassName=Class_Name FROM KQ_Class WHERE Class_No=@ClassNo
    IF @Must=0 OR CHARINDEX('X',@ClassName)>0 SET @Score=5.8   -- 灵活中的自动休息日
END
GO
/*====================== 8. 内部过程: 规律班次 (fnSetRuleClassInfo / fnGetDateClassNo) ======================*/
IF OBJECT_ID('dbo.KQ_pd_SetRuleClassInfo') IS NOT NULL DROP PROC dbo.KQ_pd_SetRuleClassInfo
GO
CREATE PROC dbo.KQ_pd_SetRuleClassInfo @ClassNo VARCHAR(20)      -- 返回1成功 / 0失败
AS
BEGIN
    DECLARE @Mode INT, @Cycle INT, @Start VARCHAR(10), @acc INT, @bgn INT, @days INT
    TRUNCATE TABLE #RuleSub
    SELECT @Mode=Rule_Mode, @Cycle=Rule_Cycle, @Start=Start_Date
      FROM KQ_RuleClass WHERE Class_No=@ClassNo
    IF @@ROWCOUNT=0 RETURN 0
    INSERT INTO #RuleSub (Shift_ClassNo, Shift_Days)
    SELECT Shift_ClassNo, Shift_Days FROM KQ_RuleClassSub WHERE Class_No=@ClassNo ORDER BY Shift_ClassNo
    IF NOT EXISTS(SELECT 1 FROM #RuleSub) RETURN 0
    SET @acc=0
    DECLARE cur_R CURSOR LOCAL FAST_FORWARD FOR SELECT Shift_Days FROM #RuleSub ORDER BY Seq
    OPEN cur_R FETCH NEXT FROM cur_R INTO @days
    WHILE @@FETCH_STATUS=0
    BEGIN
        SET @bgn=@acc SET @acc=@acc+@days
        UPDATE #RuleSub SET RangeBgn=@bgn, RangeEnd=@acc WHERE CURRENT OF cur_R
        FETCH NEXT FROM cur_R INTO @days
    END
    CLOSE cur_R DEALLOCATE cur_R
    UPDATE #Ctx SET RuleMode=@Mode, RuleCycle=@acc, RuleStart=CAST(@Start AS DATETIME) WHERE Id=1
    RETURN 1
END
GO
IF OBJECT_ID('dbo.KQ_pd_GetRuleClassNo') IS NOT NULL DROP PROC dbo.KQ_pd_GetRuleClassNo
GO
CREATE PROC dbo.KQ_pd_GetRuleClassNo @DayClassNo VARCHAR(20) OUTPUT   -- fnGetDateClassNo
AS
BEGIN
    DECLARE @CurDateDT DATETIME, @Mode INT, @Cycle INT, @Start DATETIME, @liMod INT
    SELECT @CurDateDT=CurDateDT, @Mode=RuleMode, @Cycle=RuleCycle, @Start=RuleStart FROM #Ctx WHERE Id=1
    IF @Mode=0 SET @liMod=DATEDIFF(day,@Start,@CurDateDT)                        -- 按天数轮班
    ELSE IF @Mode=2 SET @liMod=DATEDIFF(day,DATEADD(month,DATEDIFF(month,0,@CurDateDT),0),@CurDateDT)  -- 月内轮班
    ELSE SET @liMod=MONTH(@CurDateDT)-MONTH(@Start)                              -- 按月数轮班
    SET @liMod=@liMod % @Cycle
    IF @liMod<0 SET @liMod=@liMod+@Cycle
    SELECT @DayClassNo=Shift_ClassNo FROM #RuleSub WHERE @liMod>=RangeBgn AND @liMod<RangeEnd
END
GO
/*====================== 9. 内部过程: 计算并写入一天数据 (fnCalcDailyData + fnInsertOneDateData) ======================*/
IF OBJECT_ID('dbo.KQ_pd_CalcOneDay') IS NOT NULL DROP PROC dbo.KQ_pd_CalcOneDay
GO
CREATE PROC dbo.KQ_pd_CalcOneDay @CurDate VARCHAR(10), @CurDateDT DATETIME
AS
BEGIN
    SET NOCOUNT ON
    DECLARE @Mode INT, @OTMode INT,
            @Late1S INT,@Late1E INT,@Late2E INT,@Late3E INT,
            @Early1S INT,@Early1E INT,@Early2E INT,@Early3E INT,
            @MinToHour INT,@OneHour INT,@HalfHour INT,@Decimals INT,
            @InTime DATETIME,@OutTime DATETIME,@InFact DATETIME,@OutFact DATETIME,
            @InCard INT,@OutCard INT,@Deduct INT,@Overtime BIT,
            @ld_InFact DATETIME,@ld_OutFact DATETIME,@li_Minute INT,
            @li_SectMust DECIMAL(12,2),@li_SectFact DECIMAL(12,2),@li_SectOT DECIMAL(12,2),@FactSum DECIMAL(12,2),
            @li_SectLate INT,@li_SectEarly INT,@ls_SectLate VARCHAR(30),@ls_SectEarly VARCHAR(30),
            @OvertimeClass VARCHAR(2),@AbsentWork DECIMAL(12,2),@OvertimeHour DECIMAL(12,2),
            @Reason NVARCHAR(200),@LateMinute INT,@EarlyMinute INT,@LeaveHour DECIMAL(12,2),
            @TxtAbsent NVARCHAR(10),@TxtLeave NVARCHAR(10),@TxtLate NVARCHAR(10),
            @TxtEarly NVARCHAR(10),@TxtForget NVARCHAR(10),@BCardForget INT,
            @SectNo INT,@AnyCard INT,@BCardForgetFlag INT,
            @S1In VARCHAR(16),@S1Out VARCHAR(16),@S2In VARCHAR(16),@S2Out VARCHAR(16),
            @S3In VARCHAR(16),@S3Out VARCHAR(16),@S4In VARCHAR(16),@S4Out VARCHAR(16),
            @S5In VARCHAR(16),@S5Out VARCHAR(16),@OfWeek NVARCHAR(2),@BrushData VARCHAR(255)
    SELECT @Mode=Worktime_Mode, @OTMode=Overtime_Mode,
           @Late1S=Late1S,@Late1E=Late1E,@Late2E=Late2E,@Late3E=Late3E,
           @Early1S=Early1S,@Early1E=Early1E,@Early2E=Early2E,@Early3E=Early3E,
           @MinToHour=MinToHour,@OneHour=OneHour,@HalfHour=HalfHour,@Decimals=Decimals,
           @TxtAbsent=TxtAbsent,@TxtLeave=TxtLeave,@TxtLate=TxtLate,@TxtEarly=TxtEarly,
           @TxtForget=TxtForget,@BCardForget=BCardForget
      FROM #Ctx WHERE Id=1
    /*============== 1.按考勤方式计算 ==============*/
    IF @Mode=1      /* ---- 按班次刷卡 fnWorkInClass ---- */
    BEGIN
        SET @SectNo=1
        WHILE @SectNo<=5
        BEGIN
            SELECT @InTime=InTimeDT,@OutTime=OutTimeDT,@InFact=InFact,@OutFact=OutFact,
                   @Deduct=ISNULL(Deduct,0),@Overtime=Overtime
              FROM #ClassSect WHERE SectNo=@SectNo
            IF @@ROWCOUNT=0 OR @InTime IS NULL BREAK          -- 没有上班时间就退出
            SET @li_SectLate=0 SET @li_SectEarly=0 SET @ls_SectLate='' SET @ls_SectEarly=''
            SET @ld_InFact=@InFact SET @ld_OutFact=@OutFact
            IF @Overtime=0                                    -- 非加班段
            BEGIN
                SET @li_SectMust=dbo.fnKQ_MinutesBetween(@OutTime,@InTime)-@Deduct
                IF @InFact IS NOT NULL AND @OutFact IS NOT NULL
                BEGIN
                    /* 迟到 fnCalcLateData */
                    IF @InFact>@InTime
                    BEGIN
                        SET @li_Minute=dbo.fnKQ_MinutesBetween(@InFact,@InTime)
                        IF @li_Minute<=@Late3E
                        BEGIN
                            IF @li_Minute>=@Late1S
                            BEGIN
                                SET @li_SectLate=@li_Minute
                                IF @li_Minute<=@Late1E SET @ls_SectLate='1/'+CAST(@li_Minute AS VARCHAR)+','
                                ELSE IF @li_Minute<=@Late2E SET @ls_SectLate='2/'+CAST(@li_Minute AS VARCHAR)+','
                                ELSE SET @ls_SectLate='3/'+CAST(@li_Minute AS VARCHAR)+','
                            END
                            ELSE SET @ld_InFact=@InTime
                        END
                    END
                    ELSE SET @ld_InFact=@InTime
                    /* 早退 fnCalcEarlyData */
                    IF @OutFact<@OutTime
                    BEGIN
                        SET @li_Minute=dbo.fnKQ_MinutesBetween(@OutTime,@OutFact)
                        IF @li_Minute<=@Early3E
                        BEGIN
                            IF @li_Minute>=@Early1S
                            BEGIN
                                SET @li_SectEarly=@li_Minute
                                IF @li_Minute<=@Early1E SET @ls_SectEarly='1/'+CAST(@li_Minute AS VARCHAR)+','
                                ELSE IF @li_Minute<=@Early2E SET @ls_SectEarly='2/'+CAST(@li_Minute AS VARCHAR)+','
                                ELSE SET @ls_SectEarly='3/'+CAST(@li_Minute AS VARCHAR)+','
                            END
                            ELSE SET @ld_OutFact=@OutTime
                        END
                    END
                    ELSE SET @ld_OutFact=@OutTime
                    /* 段实出勤 */
                    SET @li_SectFact=dbo.fnKQ_MinutesBetween(@ld_OutFact,@ld_InFact)
                    SET @li_SectFact=dbo.fnKQ_FactWorkHour(@li_SectMust,@li_SectFact,@Deduct)
                END
                ELSE SET @li_SectFact=0
                /* 累加 fnAddUpDailyData */
                UPDATE #Ctx SET MustWork=MustWork+@li_SectMust, FactWork=FactWork+@li_SectFact,
                       LateMinute=LateMinute+@li_SectLate, LateData=LateData+@ls_SectLate,
                       EarlyMinute=EarlyMinute+@li_SectEarly, EarlyData=EarlyData+@ls_SectEarly
                 WHERE Id=1
                IF (SELECT Sect1Must FROM #Ctx WHERE Id=1)=0          -- 得到半天考勤数据
                BEGIN
                    IF NOT EXISTS(SELECT 1 FROM #ClassSect
                                   WHERE SectNo>@SectNo AND OutTimeDT IS NOT NULL AND Overtime=0)
                        UPDATE #Ctx SET Sect1Must=@li_SectMust/2.0, Sect1Fact=@li_SectFact/2.0,
                               Sect1EarlyMinute=0, Sect1EarlyData='' WHERE Id=1
                    ELSE
                        UPDATE #Ctx SET Sect1Must=@li_SectMust, Sect1Fact=@li_SectFact,
                               Sect1EarlyMinute=@li_SectEarly, Sect1EarlyData=@ls_SectEarly WHERE Id=1
                    UPDATE #Ctx SET Sect1LateMinute=@li_SectLate, Sect1LateData=@ls_SectLate WHERE Id=1
                END
            END
            ELSE                                              -- 加班段 fnCalcOvertimeData
            BEGIN
                SET @li_SectMust=dbo.fnKQ_MinutesBetween(@OutTime,@InTime)-@Deduct
                SET @li_SectOT=0
                IF @OTMode<>5 AND @InFact IS NOT NULL AND @OutFact IS NOT NULL
                BEGIN
                    IF @OTMode<>2
                    BEGIN
                        IF @InFact<@InTime SET @ld_InFact=@InTime
                        IF @OutFact>@OutTime SET @ld_OutFact=@OutTime
                    END
                    SET @li_SectOT=dbo.fnKQ_MinutesBetween(@ld_OutFact,@ld_InFact)
                    IF @OTMode<>4 SET @li_SectOT=dbo.fnKQ_FactWorkHour(@li_SectMust,@li_SectOT,@Deduct)
                END
                IF @OTMode=3                                  -- 必须加班否则旷工
                BEGIN
                    UPDATE #Ctx SET OverAbsent=OverAbsent+@li_SectMust-@li_SectOT WHERE Id=1
                    SET @li_SectOT=0
                END
                UPDATE #Ctx SET OvertimeHour=OvertimeHour+@li_SectOT WHERE Id=1
            END
            SET @SectNo=@SectNo+1
        END
    END
    ELSE IF @Mode=2  /* ---- 一天任刷一次卡 fnWorkInOneCard(True) ---- */
    BEGIN
        SET @AnyCard=0 SET @SectNo=1
        WHILE @SectNo<=5
        BEGIN
            SELECT @InTime=InTimeDT,@OutTime=OutTimeDT,@InFact=InFact,@OutFact=OutFact,
                   @Deduct=ISNULL(Deduct,0),@Overtime=Overtime,@InCard=InCard,@OutCard=OutCard
              FROM #ClassSect WHERE SectNo=@SectNo
            IF @@ROWCOUNT=0 OR @InTime IS NULL BREAK
            IF @Overtime=0
                UPDATE #Ctx SET MustWork=MustWork+(dbo.fnKQ_MinutesBetween(@OutTime,@InTime)-@Deduct) WHERE Id=1
            IF @AnyCard=0 AND (((@InCard<>2) AND (@InFact IS NOT NULL))
                            OR ((@OutCard<>2) AND (@OutFact IS NOT NULL))) SET @AnyCard=1
            SET @SectNo=@SectNo+1
        END
        IF @AnyCard=0 UPDATE #Ctx SET FactWork=0 WHERE Id=1
        ELSE UPDATE #Ctx SET FactWork=MustWork WHERE Id=1
    END
    ELSE IF @Mode=3  /* ---- 只计算刷卡时间 fnWorkInBrushTime ---- */
    BEGIN
        SELECT @FactSum=ISNULL(SUM(dbo.fnKQ_MinutesBetween(OutFact,InFact)),0)
          FROM #ClassSect WHERE InFact IS NOT NULL AND OutFact IS NOT NULL
        UPDATE #Ctx SET FactWork=@FactSum, MustWork=@FactSum WHERE Id=1
    END
    ELSE            /* ---- 免刷卡正常出勤 fnWorkInOneCard(False) ---- */
    BEGIN
        SET @SectNo=1
        WHILE @SectNo<=5
        BEGIN
            SELECT @InTime=InTimeDT,@OutTime=OutTimeDT,@Deduct=ISNULL(Deduct,0),@Overtime=Overtime
              FROM #ClassSect WHERE SectNo=@SectNo
            IF @@ROWCOUNT=0 OR @InTime IS NULL BREAK
            IF @Overtime=0
                UPDATE #Ctx SET MustWork=MustWork+(dbo.fnKQ_MinutesBetween(@OutTime,@InTime)-@Deduct) WHERE Id=1
            SET @SectNo=@SectNo+1
        END
        UPDATE #Ctx SET MustWork=dbo.fnKQ_FormatData(MustWork,@MinToHour,@OneHour,@HalfHour,@Decimals),
               FactWork=dbo.fnKQ_FormatData(MustWork,@MinToHour,@OneHour,@HalfHour,@Decimals),
               OvertimeHour=dbo.fnKQ_FormatData(OvertimeHour,@MinToHour,@OneHour,@HalfHour,@Decimals)
         WHERE Id=1
        UPDATE #Ctx SET AbsentWork=MustWork-FactWork WHERE Id=1
    END
    /*============== 2.考勤方式<>4 的公共处理 (fnCalcDailyData 后半) ==============*/
    IF @Mode<>4
    BEGIN
        IF @Mode<>3
        BEGIN
            EXEC dbo.KQ_pd_DealRestMode @CurDate, @CurDateDT         -- 按休息方式计算
            IF (SELECT Overtime_Mode FROM #Ctx WHERE Id=1)=5
                UPDATE #Ctx SET OvertimeHour=0 WHERE Id=1            -- 不算加班
        END
        /* 分钟转小时 */
        UPDATE #Ctx SET
               MustWork=dbo.fnKQ_FormatData(MustWork,@MinToHour,@OneHour,@HalfHour,@Decimals),
               FactWork=dbo.fnKQ_FormatData(FactWork,@MinToHour,@OneHour,@HalfHour,@Decimals),
               OvertimeHour=dbo.fnKQ_FormatData(OvertimeHour,@MinToHour,@OneHour,@HalfHour,@Decimals),
               OverAbsent=dbo.fnKQ_FormatData(OverAbsent,@MinToHour,@OneHour,@HalfHour,@Decimals)
         WHERE Id=1
        /* 旷工 */
        UPDATE #Ctx SET AbsentWork=MustWork-FactWork
                        -dbo.fnKQ_FormatData(LateMinute+EarlyMinute,@MinToHour,@OneHour,@HalfHour,@Decimals)
                        +OverAbsent WHERE Id=1
        UPDATE #Ctx SET AbsentWork=0 WHERE Id=1 AND AbsentWork<0
        /* 迟到早退不扣全勤 */
        UPDATE #Ctx SET FactWork=FactWork
                        +dbo.fnKQ_FormatData(LateMinute+EarlyMinute,@MinToHour,@OneHour,@HalfHour,@Decimals)
         WHERE Id=1 AND LateMinute+EarlyMinute>0 AND @MinToHour IS NOT NULL
           AND (SELECT IsDeducte FROM #Ctx WHERE Id=1)=0
        EXEC dbo.KQ_pd_DealLeaveData @CurDate                        -- 请假异常处理
        EXEC dbo.KQ_pd_DealOtherException @CurDate                   -- 其它异常
        UPDATE #Ctx SET FactWork=0    WHERE Id=1 AND FactWork<0
        UPDATE #Ctx SET MustWork=0    WHERE Id=1 AND MustWork<0
        UPDATE #Ctx SET OvertimeHour=0 WHERE Id=1 AND OvertimeHour<0
        UPDATE #Ctx SET OverAbsent=0  WHERE Id=1 AND OverAbsent<0
        UPDATE #Ctx SET AbsentWork=0  WHERE Id=1 AND AbsentWork<0
        /* 平时加班作正常出勤 / 法定假上班作正常出勤 */
        SELECT @OvertimeClass=OvertimeClass FROM #Ctx WHERE Id=1
        IF (SELECT IsOverTimeAsWorkTime FROM #Ctx WHERE Id=1)=1 AND @OvertimeClass='P'
            UPDATE #Ctx SET MustWork=MustWork+OvertimeHour, FactWork=FactWork+OvertimeHour,
                   OvertimeHour=0, OvertimeClass='' WHERE Id=1
        SELECT @OvertimeClass=OvertimeClass FROM #Ctx WHERE Id=1
        IF (SELECT IsHolidayAsWorkTime FROM #Ctx WHERE Id=1)=1 AND @OvertimeClass='J'
            UPDATE #Ctx SET MustWork=OvertimeHour, FactWork=OvertimeHour,
                   OvertimeHour=0, OvertimeClass='', Reason='' WHERE Id=1
    END
    /*============== 3.写入一天结果 (fnInsertOneDateData) ==============*/
    SELECT @OvertimeClass=OvertimeClass, @AbsentWork=AbsentWork, @LeaveHour=LeaveHour,
           @LateMinute=LateMinute, @EarlyMinute=EarlyMinute, @Reason=Reason,
           @OvertimeHour=OvertimeHour
      FROM #Ctx WHERE Id=1
    IF @OvertimeHour<=0 SET @OvertimeClass=''
    IF @AbsentWork<=0 SET @AbsentWork=0 ELSE SET @Reason=@Reason+N','+@TxtAbsent
    IF @LeaveHour>0 SET @Reason=@Reason+N','+@TxtLeave
    IF @LateMinute>0 SET @Reason=@Reason+N','+@TxtLate
    IF @EarlyMinute>0 SET @Reason=@Reason+N','+@TxtEarly
    SET @Reason=SUBSTRING(@Reason,2,40)
    IF @OvertimeHour*60<=(SELECT OvertimeBig FROM #Ctx WHERE Id=1)
    BEGIN SET @OvertimeHour=0 SET @OvertimeClass='' END
    /* 各段实际时间字符串 + 漏刷卡标志 */
    SET @S1In=NULL SET @S1Out=NULL SET @S2In=NULL SET @S2Out=NULL
    SET @S3In=NULL SET @S3Out=NULL SET @S4In=NULL SET @S4Out=NULL
    SET @S5In=NULL SET @S5Out=NULL SET @BCardForgetFlag=0 SET @SectNo=1
    WHILE @SectNo<=5
    BEGIN
        SELECT @InTime=InTimeDT,@OutTime=OutTimeDT,@InFact=InFact,@OutFact=OutFact
          FROM #ClassSect WHERE SectNo=@SectNo
        IF (@InTime IS NULL OR @OutTime IS NULL) AND @Mode<>3 BREAK
        IF @InFact IS NOT NULL
        BEGIN
            IF @OutFact IS NULL SET @BCardForgetFlag=1
            IF @SectNo=1 SET @S1In=CONVERT(VARCHAR(16),@InFact,120)
            ELSE IF @SectNo=2 SET @S2In=CONVERT(VARCHAR(16),@InFact,120)
            ELSE IF @SectNo=3 SET @S3In=CONVERT(VARCHAR(16),@InFact,120)
            ELSE IF @SectNo=4 SET @S4In=CONVERT(VARCHAR(16),@InFact,120)
            ELSE IF @SectNo=5 SET @S5In=CONVERT(VARCHAR(16),@InFact,120)
        END
        IF @OutFact IS NOT NULL
        BEGIN
            IF @InFact IS NULL SET @BCardForgetFlag=1
            IF @SectNo=1 SET @S1Out=CONVERT(VARCHAR(16),@OutFact,120)
            ELSE IF @SectNo=2 SET @S2Out=CONVERT(VARCHAR(16),@OutFact,120)
            ELSE IF @SectNo=3 SET @S3Out=CONVERT(VARCHAR(16),@OutFact,120)
            ELSE IF @SectNo=4 SET @S4Out=CONVERT(VARCHAR(16),@OutFact,120)
            ELSE IF @SectNo=5 SET @S5Out=CONVERT(VARCHAR(16),@OutFact,120)
        END
        SET @SectNo=@SectNo+1
    END
    /* 刷卡数据 Brush_Data (fnGetBrushData) */
    IF @Mode<>4
        SELECT @BrushData=LEFT(ISNULL(STUFF((
            SELECT ','+CASE WHEN pc.Brush_Date>@CurDate
                            THEN dbo.fnKQ_ChangeTime(pc.Brush_Date,pc.Brush_Time,@CurDate)
                            ELSE pc.Brush_Time END
              FROM #PersonCard pc
             WHERE pc.Brush_Date>=@CurDate
               AND EXISTS(SELECT 1 FROM #ClassSect cs
                           WHERE cs.InTimeDT IS NOT NULL AND cs.OutTimeDT IS NOT NULL
                             AND pc.Brush_TimeDT>=cs.InTimeBgn AND pc.Brush_TimeDT<=cs.OutTimeEnd)
             ORDER BY pc.Card_Index
             FOR XML PATH(''),TYPE).value('.','VARCHAR(MAX)'),1,1,''),''),255)
    ELSE SET @BrushData=''
    /* 漏刷卡 (旷工>1小时 且 启用漏刷卡 且 有单边刷卡) */
    IF @BCardForget=1 AND @AbsentWork>1 AND @BCardForgetFlag=1 SET @Reason=@TxtForget
    SET @OfWeek=SUBSTRING(N'一二三四五六日',(DATEPART(weekday,@CurDateDT)+@@DATEFIRST-2)%7+1,1)
    /*INSERT INTO #Daily (Person_ID,Worktime_Date,OfClass,OfClassX,OfClassY,OfClassZ,*/
	INSERT INTO #Daily (Person_ID, Worktime_Date, OfWeek, Class_No, Class_Data, Brush_Data,
        Sect1_InFact,Sect1_OutFact,Sect2_InFact,Sect2_OutFact,Sect3_InFact,Sect3_OutFact,
        Sect4_InFact,Sect4_OutFact,Sect5_InFact,Sect5_OutFact,
        Must_Work,Fact_Work,Absent_Work,Reason,Leave_Hour,Leave_Data,Leave_Name,
        Overtime_Hour,Overtime_Class,Late_Minute,Late_Data,Early_Minute,Early_Data)
    SELECT c.Person_ID, @CurDate, @OfWeek, c.ClassNo, c.ClassData, @BrushData,
           ISNULL(@S1In,''),ISNULL(@S1Out,''),ISNULL(@S2In,''),ISNULL(@S2Out,''),
           ISNULL(@S3In,''),ISNULL(@S3Out,''),ISNULL(@S4In,''),ISNULL(@S4Out,''),
           ISNULL(@S5In,''),ISNULL(@S5Out,''),
           c.MustWork, c.FactWork, @AbsentWork, @Reason, c.LeaveHour, c.LeaveData, c.LeaveName,
           @OvertimeHour, @OvertimeClass, c.LateMinute, c.LateData, c.EarlyMinute, c.EarlyData
      FROM #Ctx c WHERE c.Id=1
END
GO
IF OBJECT_ID('dbo.KQ_pd_CalcOneDayFull') IS NOT NULL DROP PROC dbo.KQ_pd_CalcOneDayFull
GO
CREATE PROC dbo.KQ_pd_CalcOneDayFull @ClassNo VARCHAR(20), @CurDate VARCHAR(10), @CurDateDT DATETIME
AS                     -- 对应 fnCalcOneDayData: 设置班次→初始化→匹配刷卡→计算→写入
BEGIN
    DECLARE @r INT
    EXEC @r = dbo.KQ_pd_SetClassInfo @ClassNo
    IF @r = 0 RETURN 0                       -- 没有找到班次, 跳过此天
    EXEC dbo.KQ_pd_InitDailyInfo
    EXEC dbo.KQ_pd_MatchClassSect @CurDateDT
    EXEC dbo.KQ_pd_CalcOneDay @CurDate, @CurDateDT
    RETURN 1
END
GO
IF OBJECT_ID('dbo.KQ_pd_CalcDaily') IS NOT NULL DROP PROC dbo.KQ_pd_CalcDaily
GO
/*
-- 是否启用审批流 @bAudit=1 时, 异常单/增补刷卡需 AD_Auditing.ADState='11111111'
EXEC dbo.KQ_pd_CalcDaily '2024-11-01', '2024-11-18', '1001',
-- 查看结果
SELECT * FROM KQ_Daily WHERE Worktime_Date BETWEEN '2024-11-01' AND '2024-11-18'
*/
CREATE PROC dbo.KQ_pd_CalcDaily
    @DateBgn     VARCHAR(10),          -- 开始日期 yyyy-mm-dd
    @DateEnd     VARCHAR(10),          -- 结束日期
    @PersonList varchar(8000) = '',
    @bAudit      BIT = 0,              -- 是否启用审批流程(对应 Is_Auditing 参数)
    @BCardForget BIT = 0,              -- 是否启用漏刷卡功能(原程序中该开关被注释, 恒为False)
    @TableSuffix VARCHAR(20) = ''      -- 账套后缀: ''=活动表, 'History'=历史表 (对应 fnGetTableName)
AS
BEGIN
    SET NOCOUNT ON
    DECLARE @DateBgnDT DATETIME, @DateEndDT DATETIME
    SET @DateBgnDT=CAST(@DateBgn AS DATETIME) SET @DateEndDT=CAST(@DateEnd AS DATETIME)
    DECLARE @Person_ID INT, @Person_Name NVARCHAR(30), @Class_No VARCHAR(20),
            @WorktimeMode INT, @OTMode INT, @RestMode INT, @RestDays VARCHAR(60),
            @OnWork VARCHAR(10), @OffWork VARCHAR(10), @IsOTWT BIT, @IsHoliWT BIT,
            @CurDate VARCHAR(10), @CurDateDT DATETIME, @DayClassNo VARCHAR(20),
            @CurClassNo VARCHAR(20), @ClassType CHAR(1), @PriorClassNo VARCHAR(20),
            @SubNo VARCHAR(20), @Score DECIMAL(12,2), @RecIdx INT, @BestNo VARCHAR(20), @BestRec INT,
            @MaxIdx INT, @cur INT, @found INT, @r INT,
            @DailyTbl SYSNAME, @sql NVARCHAR(4000)
    /*========== 0.人员范围: 若调用方未建 #Person 则统计全部人员 (fnPreparePerson) ==========*/
    IF OBJECT_ID('tempdb..#Person') IS NULL
    BEGIN
        CREATE TABLE #Person (Person_ID INT PRIMARY KEY)
        /*INSERT INTO #Person SELECT Person_ID FROM KQ_Person*/
    END
	IF NULLIF(@PersonList,'') IS NOT NULL
    BEGIN
        DECLARE @tmp varchar(8000), @item varchar(20), @p int
        SET @tmp = REPLACE(@PersonList,' ','') + ','
        SET @p = CHARINDEX(',',@tmp)
        WHILE @p > 1
        BEGIN
            SET @item = LEFT(@tmp,@p-1)
            IF ISNUMERIC(@item)=1
                INSERT #Person SELECT CAST(@item AS int)
                   WHERE NOT EXISTS(SELECT 1 FROM #Person WHERE Person_ID=CAST(@item AS int))
            SET @tmp = SUBSTRING(@tmp,@p+1,8000)
            SET @p = CHARINDEX(',',@tmp)
        END
    END
    ELSE
        INSERT #Person SELECT Person_ID FROM KQ_Person
    /*========== 1.公共临时表 ==========*/
    IF OBJECT_ID('tempdb..#Ctx') IS NOT NULL DROP TABLE #Ctx
    CREATE TABLE #Ctx (
        Id INT PRIMARY KEY, Person_ID INT, Person_Name NVARCHAR(30),
        Worktime_Mode INT, Overtime_Mode INT, Rest_Mode INT, Rest_Days VARCHAR(60),
        OnWork_Date VARCHAR(10), OffWork_Date VARCHAR(10),
        IsOverTimeAsWorkTime BIT, IsHolidayAsWorkTime BIT,
        RecIndex INT, CurDateDT DATETIME, BCardForget INT,
        ClassNo VARCHAR(20), ClassName NVARCHAR(50), ClassData VARCHAR(100),
        RuleMode INT, RuleCycle INT, RuleStart DATETIME,
        Late1S INT, Late1E INT, Late2E INT, Late3E INT,
        Early1S INT, Early1E INT, Early2E INT, Early3E INT,
        MinToHour INT, OneHour INT, HalfHour INT, Decimals INT,
        LeaveDatum INT, OvertimeDatum INT, OvertimeBig INT,
        IsDeducte INT, IsDeductLE INT, OutAddMinute INT,
        TxtAbsent NVARCHAR(10), TxtLeave NVARCHAR(10), TxtLate NVARCHAR(10), TxtEarly NVARCHAR(10),
        TxtFillClass NVARCHAR(10), TxtAdjustRest NVARCHAR(10), TxtFillAttend NVARCHAR(10), TxtForget NVARCHAR(10),
        MustWork DECIMAL(12,2), FactWork DECIMAL(12,2),
        OvertimeHour DECIMAL(12,2), OvertimeClass VARCHAR(2),
        LateMinute INT, LateData VARCHAR(200), EarlyMinute INT, EarlyData VARCHAR(200),
        Reason NVARCHAR(200), AbsentWork DECIMAL(12,2),
        LeaveHour DECIMAL(12,2), LeaveData VARCHAR(200), LeaveName NVARCHAR(200),
        OverAbsent DECIMAL(12,2),
        Sect1Must DECIMAL(12,2), Sect1Fact DECIMAL(12,2),
        Sect1LateMinute INT, Sect1EarlyMinute INT,
        Sect1LateData VARCHAR(200), Sect1EarlyData VARCHAR(200))
    INSERT INTO #Ctx (Id, RecIndex, BCardForget, OutAddMinute,
        TxtAbsent, TxtLeave, TxtLate, TxtEarly, TxtFillClass, TxtAdjustRest, TxtFillAttend, TxtForget)
    VALUES (1, 0, @BCardForget, 30,
            N'旷工', N'请假', N'迟到', N'早退', N'调休补班', N'调休', N'补出勤', N'漏刷卡')
    /* 装载考勤参数 (fnInitAttendParam) */
    UPDATE c SET
        c.Late1S=ISNULL(p.late1s,0),      c.Late1E=ISNULL(p.late1e,0),
        c.Late2E=ISNULL(p.late2e,0),      c.Late3E=ISNULL(p.late3e,0),
        c.Early1S=ISNULL(p.early1s,0),    c.Early1E=ISNULL(p.early1e,0),
        c.Early2E=ISNULL(p.early2e,0),    c.Early3E=ISNULL(p.early3e,0),
        c.OneHour=ISNULL(p.onehour,0),    c.HalfHour=ISNULL(p.halfhour,0),
        c.MinToHour=ISNULL(p.mintohour,0),c.Decimals=ISNULL(p.decimals,0),
        c.LeaveDatum=ISNULL(p.leave_datum,0),   c.OvertimeDatum=ISNULL(p.overtime_datum,0),
        c.OvertimeBig=ISNULL(p.overtimebig,0),  c.IsDeducte=ISNULL(p.is_deducte,0),
        c.IsDeductLE=ISNULL(p.isdeductle,0),    c.OutAddMinute=ISNULL(p.outaddminute,30)
    FROM #Ctx c CROSS JOIN (
        SELECT
          MAX(CASE WHEN Param_Code='late1s'           THEN CAST(Param_Value AS INT) END) late1s,
          MAX(CASE WHEN Param_Code='late1e'           THEN CAST(Param_Value AS INT) END) late1e,
          MAX(CASE WHEN Param_Code='late2e'           THEN CAST(Param_Value AS INT) END) late2e,
          MAX(CASE WHEN Param_Code='late3e'           THEN CAST(Param_Value AS INT) END) late3e,
          MAX(CASE WHEN Param_Code='early1s'          THEN CAST(Param_Value AS INT) END) early1s,
          MAX(CASE WHEN Param_Code='early1e'          THEN CAST(Param_Value AS INT) END) early1e,
          MAX(CASE WHEN Param_Code='early2e'          THEN CAST(Param_Value AS INT) END) early2e,
          MAX(CASE WHEN Param_Code='early3e'          THEN CAST(Param_Value AS INT) END) early3e,
          MAX(CASE WHEN Param_Code='onehour'          THEN CAST(Param_Value AS INT) END) onehour,
          MAX(CASE WHEN Param_Code='halfhour'         THEN CAST(Param_Value AS INT) END) halfhour,
          MAX(CASE WHEN Param_Code='mintohour'        THEN CAST(Param_Value AS INT) END) mintohour,
          MAX(CASE WHEN Param_Code='decimal'          THEN CAST(Param_Value AS INT) END) decimals,
          MAX(CASE WHEN Param_Code='leave_standard'   THEN CAST(Param_Value AS INT) END) leave_datum,
          MAX(CASE WHEN Param_Code='overtime_standard'THEN CAST(Param_Value AS INT) END) overtime_datum,
          MAX(CASE WHEN Param_Code='overtimebig'      THEN CAST(Param_Value AS INT) END) overtimebig,
          MAX(CASE WHEN Param_Code='is_deducte'       THEN CAST(Param_Value AS INT) END) is_deducte,
          MAX(CASE WHEN Param_Code='isdeductle'       THEN CAST(Param_Value AS INT) END) isdeductle,
          MAX(CASE WHEN Param_Code='voutaddminute'    THEN CAST(Param_Value AS INT) END) outaddminute
        FROM KQ_SysParam) p
     WHERE c.Id=1
    IF OBJECT_ID('tempdb..#ClassSect') IS NOT NULL DROP TABLE #ClassSect
    CREATE TABLE #ClassSect (
        SectNo INT PRIMARY KEY, TimeIn VARCHAR(5), TimeOut VARCHAR(5),
        IncBgnIn INT, IncEndIn INT, IncBgnOut INT, IncEndOut INT,
        InCard INT, OutCard INT, Deduct INT, Overtime BIT,
        InTimeDT DATETIME NULL, OutTimeDT DATETIME NULL,
        InTimeBgn DATETIME NULL, InTimeEnd DATETIME NULL,
        OutTimeBgn DATETIME NULL, OutTimeEnd DATETIME NULL,
        InFact DATETIME NULL, OutFact DATETIME NULL)
    IF OBJECT_ID('tempdb..#PersonCard') IS NOT NULL DROP TABLE #PersonCard
    CREATE TABLE #PersonCard (Card_Index INT IDENTITY PRIMARY KEY,
        Brush_Date VARCHAR(10), Brush_Time VARCHAR(8), Data_Flag INT, Brush_TimeDT DATETIME)
    IF OBJECT_ID('tempdb..#AdjClass') IS NOT NULL DROP TABLE #AdjClass
    CREATE TABLE #AdjClass (Adjust_Date VARCHAR(10), Class_No VARCHAR(20))
    IF OBJECT_ID('tempdb..#Leave') IS NOT NULL DROP TABLE #Leave
    CREATE TABLE #Leave (Leave_Date VARCHAR(10), Kind_No VARCHAR(20), Kind_Name NVARCHAR(50),
                         Leave_Hour DECIMAL(12,2), Is_Deduct BIT, IsOutLeave BIT)
    IF OBJECT_ID('tempdb..#AdjRest') IS NOT NULL DROP TABLE #AdjRest
    CREATE TABLE #AdjRest (Adjust_Date VARCHAR(10), Adjust_Class INT, Adjust_Hour DECIMAL(12,2))
    IF OBJECT_ID('tempdb..#OverTime') IS NOT NULL DROP TABLE #OverTime
    CREATE TABLE #OverTime (Over_Date VARCHAR(10), Over_Hour DECIMAL(12,2))
    IF OBJECT_ID('tempdb..#FillAttend') IS NOT NULL DROP TABLE #FillAttend
    CREATE TABLE #FillAttend (Fill_Date VARCHAR(10), Fill_Class INT, Fill_Hour DECIMAL(12,2))
    IF OBJECT_ID('tempdb..#RuleSub') IS NOT NULL DROP TABLE #RuleSub
    CREATE TABLE #RuleSub (Seq INT IDENTITY PRIMARY KEY, Shift_ClassNo VARCHAR(20),
                           Shift_Days INT, RangeBgn INT, RangeEnd INT)
    IF OBJECT_ID('tempdb..#AgileScore') IS NOT NULL DROP TABLE #AgileScore
    CREATE TABLE #AgileScore (ClassNo VARCHAR(20), Score DECIMAL(12,2), RecIndex INT)
    IF OBJECT_ID('tempdb..#AgileFacts') IS NOT NULL DROP TABLE #AgileFacts
    CREATE TABLE #AgileFacts (ClassNo VARCHAR(20), SectNo INT, InFact DATETIME, OutFact DATETIME)
    /*========== 2.收集刷卡数据 (fnCollectBrushCard) ==========*/
    IF OBJECT_ID('tempdb..#BrushCard') IS NOT NULL DROP TABLE #BrushCard
    CREATE TABLE #BrushCard (Person_ID INT, Brush_Date VARCHAR(10), Brush_Time VARCHAR(8), Data_Flag INT)
    INSERT INTO #BrushCard
    SELECT DISTINCT Person_ID, Brush_Date, Brush_Time, Data_Flag
      FROM KQ_Download
     WHERE ISNULL(Data_Flag,0)<20
       AND Brush_Date>=CONVERT(VARCHAR(10),DATEADD(day,-1,@DateBgnDT),120)
       AND Brush_Date<=CONVERT(VARCHAR(10),DATEADD(day, 1,@DateEndDT),120)
       AND Person_ID IN (SELECT Person_ID FROM #Person)
    INSERT INTO #BrushCard
    SELECT DISTINCT s.Person_ID, s.Supply_Date, s.Supply_Time, s.Supply_Class    -- 增补刷卡
      FROM KQ_SupplyTime s
     WHERE s.Supply_Date>=CONVERT(VARCHAR(10),DATEADD(day,-1,@DateBgnDT),120)
       AND s.Supply_Date<=CONVERT(VARCHAR(10),DATEADD(day, 1,@DateEndDT),120)
       AND s.Person_ID IN (SELECT Person_ID FROM #Person)
       /*AND (@bAudit=0 OR EXISTS(SELECT 1 FROM AD_Auditing a WHERE a.BillIDKEY=s.ID_Key AND a.Bill_TableName='KQ_SupplyTime' AND a.ADState='11111111'))*/
    /*========== 3.日报结果临时表 (#Daily) ==========*/
    IF OBJECT_ID('tempdb..#Daily') IS NOT NULL DROP TABLE #Daily
    CREATE TABLE #Daily (
        Person_ID INT, Worktime_Date VARCHAR(10), OfWeek NVARCHAR(4),
        Class_No VARCHAR(20), Class_Data VARCHAR(100), Brush_Data VARCHAR(255),
        Sect1_InFact VARCHAR(16), Sect1_OutFact VARCHAR(16),
        Sect2_InFact VARCHAR(16), Sect2_OutFact VARCHAR(16),
        Sect3_InFact VARCHAR(16), Sect3_OutFact VARCHAR(16),
        Sect4_InFact VARCHAR(16), Sect4_OutFact VARCHAR(16),
        Sect5_InFact VARCHAR(16), Sect5_OutFact VARCHAR(16),
        Must_Work DECIMAL(12,2), Fact_Work DECIMAL(12,2), Absent_Work DECIMAL(12,2),
        Reason NVARCHAR(60), Leave_Hour DECIMAL(12,2), Leave_Data VARCHAR(100), Leave_Name NVARCHAR(100),
        Overtime_Hour DECIMAL(12,2), Overtime_Class VARCHAR(2),
        Late_Minute INT, Late_Data VARCHAR(100), Early_Minute INT, Early_Data VARCHAR(100))
    /*========== 4.逐人计算 (fnCycleDealPerson) ==========*/
    DECLARE cur_Person CURSOR LOCAL FAST_FORWARD FOR
        SELECT A.Person_ID, ISNULL(B.Person_Name,N''), A.Class_No,
               ISNULL(A.Worktime_Mode,1), ISNULL(A.Overtime_Mode,0),
               ISNULL(A.Rest_Mode,0), ISNULL(A.Rest_Days,''),
               CASE WHEN ISNULL(B.OnWork_Date,'')=''  THEN '' ELSE CONVERT(VARCHAR(10),CAST(B.OnWork_Date  AS DATETIME),120) END,
               CASE WHEN ISNULL(B.OffWork_Date,'')='' THEN '' ELSE CONVERT(VARCHAR(10),CAST(B.OffWork_Date AS DATETIME),120) END,
               ISNULL(A.IsOverTimeAsWorkTime,0), ISNULL(A.IsHolidayAsWorkTime,0)
          FROM KQ_Person A LEFT JOIN ST_Person B ON B.Person_ID=A.Person_ID
         WHERE A.Person_ID IN (SELECT Person_ID FROM #Person)
         ORDER BY A.Class_No, A.Person_ID
    OPEN cur_Person
    FETCH NEXT FROM cur_Person INTO @Person_ID,@Person_Name,@Class_No,
            @WorktimeMode,@OTMode,@RestMode,@RestDays,@OnWork,@OffWork,@IsOTWT,@IsHoliWT
    WHILE @@FETCH_STATUS=0
    BEGIN
        IF LTRIM(RTRIM(ISNULL(@Class_No,'')))<>''                    -- 班次为空跳过
        BEGIN
            IF @WorktimeMode NOT IN (1,2,3,4) SET @WorktimeMode=1    -- 未知方式按"按班次刷卡"
            /* fnInitAttendInfo */
            UPDATE #Ctx SET Person_ID=@Person_ID, Person_Name=@Person_Name,
                   Worktime_Mode=@WorktimeMode, Overtime_Mode=@OTMode,
                   Rest_Mode=@RestMode, Rest_Days=@RestDays,
                   OnWork_Date=@OnWork, OffWork_Date=@OffWork,
                   IsOverTimeAsWorkTime=@IsOTWT, IsHolidayAsWorkTime=@IsHoliWT,
                   RecIndex=0, CurDateDT=NULL, ClassNo='', ClassName='', ClassData='',
                   RuleMode=0, RuleCycle=0, RuleStart=NULL
             WHERE Id=1
            /* 装载个人原始刷卡记录 (fnLoadPersonData) */
            TRUNCATE TABLE #PersonCard
            INSERT INTO #PersonCard (Brush_Date, Brush_Time, Data_Flag, Brush_TimeDT)
            SELECT Brush_Date, Brush_Time, Data_Flag, CAST(Brush_Date+' '+Brush_Time AS DATETIME)
              FROM #BrushCard WHERE Person_ID=@Person_ID
             ORDER BY Brush_Date, Brush_Time
            /* 装载个人异常数据 (fnLoadExceptionData, 含审批流过滤) */
            TRUNCATE TABLE #AdjClass
            INSERT INTO #AdjClass SELECT Adjust_Date, Class_No FROM KQ_AdjustClass a
             WHERE a.Person_ID=@Person_ID AND a.Adjust_Date BETWEEN @DateBgn AND @DateEnd
               /* AND (@bAudit=0 OR EXISTS(SELECT 1 FROM AD_Auditing x  WHERE x.BillIDKEY=a.ID_Key AND x.Bill_TableName='KQ_AdjustClass' AND x.ADState='11111111'))*/
            TRUNCATE TABLE #Leave
            INSERT INTO #Leave
            SELECT l.Leave_Date, k.Kind_No, k.Kind_Name, l.Leave_Hour, ISNULL(k.Is_Deduct,0), ISNULL(l.IsOutLeave,0)
              FROM KQ_Leave l LEFT JOIN KQ_LeaveKind k ON k.Kind_No=l.Kind_No
             WHERE l.Person_ID=@Person_ID AND l.Leave_Date BETWEEN @DateBgn AND @DateEnd
              /*  AND (@bAudit=0 OR EXISTS(SELECT 1 FROM AD_Auditing x
                     WHERE x.BillIDKEY=l.ID_Key AND x.Bill_TableName='KQ_Leave' AND x.ADState='11111111'))*/
            TRUNCATE TABLE #AdjRest
            INSERT INTO #AdjRest SELECT Adjust_Date, Adjust_Class, Adjust_Hour FROM KQ_AdjustRest a
             WHERE a.Person_ID=@Person_ID AND a.Adjust_Date BETWEEN @DateBgn AND @DateEnd
              /*  AND (@bAudit=0 OR EXISTS(SELECT 1 FROM AD_Auditing x
                     WHERE x.BillIDKEY=a.ID_Key AND x.Bill_TableName='KQ_AdjustRest' AND x.ADState='11111111'))*/
            TRUNCATE TABLE #OverTime
            INSERT INTO #OverTime SELECT Over_Date, Over_Hour FROM KQ_OverTime a
             WHERE a.Person_ID=@Person_ID AND a.Over_Date BETWEEN @DateBgn AND @DateEnd
              /*  AND (@bAudit=0 OR EXISTS(SELECT 1 FROM AD_Auditing x
                     WHERE x.BillIDKEY=a.ID_Key AND x.Bill_TableName='KQ_OverTime' AND x.ADState='11111111'))*/
            TRUNCATE TABLE #FillAttend
            INSERT INTO #FillAttend SELECT Fill_Date, Fill_Class, Fill_Hour FROM KQ_FillAttend a
             WHERE a.Person_ID=@Person_ID AND a.Fill_Date BETWEEN @DateBgn AND @DateEnd
              /*  AND (@bAudit=0 OR EXISTS(SELECT 1 FROM AD_Auditing x
                     WHERE x.BillIDKEY=a.ID_Key AND x.Bill_TableName='KQ_FillAttend' AND x.ADState='11111111'))*/
            /* 班次类型: A正常 B规律 C灵活 其他=自定义 */
            SET @ClassType=LEFT(@Class_No,1)
            SET @CurClassNo='' SET @PriorClassNo=''
            IF @ClassType='C' AND NOT EXISTS(SELECT 1 FROM KQ_AgileClassSub WHERE Class_No=@Class_No) SET @ClassType='X'
            IF @ClassType NOT IN ('A','B','C')
               AND NOT EXISTS(SELECT 1 FROM KQ_DefineClassSub WHERE Class_No=@Class_No) SET @ClassType='X'
            SET @CurDateDT=@DateBgnDT
            WHILE @CurDateDT<=@DateEndDT AND @ClassType<>'X'
            BEGIN
                SET @CurDate=CONVERT(VARCHAR(10),@CurDateDT,120)
                UPDATE #Ctx SET CurDateDT=@CurDateDT WHERE Id=1
                /* 未上岗/已离职跳过 (fnDateWorking) */
                IF (@OnWork<>'' AND @CurDate<@OnWork) OR (@OffWork<>'' AND @CurDate>=@OffWork)
                BEGIN SET @CurDateDT=@CurDateDT+1 CONTINUE END
                /*---------- 灵活班次 ----------*/
                IF @ClassType='C' AND EXISTS(SELECT 1 FROM #AdjClass WHERE Adjust_Date=@CurDate)
                BEGIN                                   -- 当天有调班按普通方式
                    SELECT @DayClassNo=Class_No FROM #AdjClass WHERE Adjust_Date=@CurDate
                    SET @PriorClassNo=@DayClassNo
                    EXEC dbo.KQ_pd_CalcOneDayFull @DayClassNo, @CurDate, @CurDateDT
                END
                ELSE IF @ClassType='C'
                BEGIN
                    /*---- 各子班次评分取最优 (fnCalcAgileClass) ----*/
                    TRUNCATE TABLE #AgileScore TRUNCATE TABLE #AgileFacts
                    EXEC dbo.KQ_pd_InitDailyInfo
                    DECLARE cur_Agile CURSOR LOCAL FAST_FORWARD FOR
                        SELECT Shift_ClassNo FROM KQ_AgileClassSub WHERE Class_No=@Class_No ORDER BY Shift_ClassNo
                    OPEN cur_Agile FETCH NEXT FROM cur_Agile INTO @SubNo
                    WHILE @@FETCH_STATUS=0
                    BEGIN
                        EXEC dbo.KQ_pd_SetClassInfo @SubNo
                        /* fnLocateFirstBrushCard: 定位当天第一笔刷卡 */
                        SELECT @MaxIdx=ISNULL(MAX(Card_Index),0) FROM #PersonCard
                        IF @MaxIdx>0
                        BEGIN
                            SELECT @cur=RecIndex+1 FROM #Ctx WHERE Id=1
                            IF @cur>@MaxIdx SET @cur=@MaxIdx
                            SET @found=@cur-1
                            WHILE @cur>=1
                            BEGIN
                                IF (SELECT Brush_Date FROM #PersonCard WHERE Card_Index=@cur)<@CurDate OR @cur=1
                                BEGIN SET @found=@cur-1 BREAK END
                                SET @cur=@cur-1
                            END
                            UPDATE #Ctx SET RecIndex=@found WHERE Id=1
                        END
                        EXEC dbo.KQ_pd_MatchClassSect @CurDateDT
                        INSERT INTO #AgileFacts SELECT @SubNo, SectNo, InFact, OutFact FROM #ClassSect
                        SELECT @RecIdx=RecIndex FROM #Ctx WHERE Id=1
                        EXEC dbo.KQ_pd_CalcClassScore @SubNo, @PriorClassNo, @Score OUTPUT
                        INSERT INTO #AgileScore VALUES(@SubNo, @Score, @RecIdx)
                        FETCH NEXT FROM cur_Agile INTO @SubNo
                    END
                    CLOSE cur_Agile DEALLOCATE cur_Agile
                    SELECT TOP 1 @BestNo=ClassNo, @BestRec=RecIndex FROM #AgileScore ORDER BY Score DESC
                    IF @BestNo IS NOT NULL
                    BEGIN
                        EXEC dbo.KQ_pd_SetClassInfo @BestNo              -- 恢复最佳班次
                        UPDATE cs SET cs.InFact=f.InFact, cs.OutFact=f.OutFact
                          FROM #ClassSect cs JOIN #AgileFacts f
                            ON f.ClassNo=@BestNo AND f.SectNo=cs.SectNo
                        UPDATE #Ctx SET RecIndex=@BestRec WHERE Id=1
                        EXEC dbo.KQ_pd_CalcOneDay @CurDate, @CurDateDT
                        SET @PriorClassNo=@BestNo
                    END
                END
                /*---------- 正常 / 规律 / 自定义班次 ----------*/
                ELSE
                BEGIN
                    IF EXISTS(SELECT 1 FROM #AdjClass WHERE Adjust_Date=@CurDate)
                    BEGIN
                        SELECT @DayClassNo=Class_No FROM #AdjClass WHERE Adjust_Date=@CurDate
                        IF LEFT(@DayClassNo,1)='B'                       -- 调整为规律班次
                        BEGIN
                            IF ISNULL(@CurClassNo,'')<>@DayClassNo
                            BEGIN
                                EXEC @r=dbo.KQ_pd_SetRuleClassInfo @DayClassNo
                                IF @r=0 BEGIN SET @CurDateDT=@CurDateDT+1 CONTINUE END
                                SET @CurClassNo=@DayClassNo
                            END
                            EXEC dbo.KQ_pd_GetRuleClassNo @DayClassNo OUTPUT
                        END
                        EXEC dbo.KQ_pd_CalcOneDayFull @DayClassNo, @CurDate, @CurDateDT
                    END
                    ELSE
                    BEGIN
                        IF @ClassType='A' SET @DayClassNo=@Class_No      -- 正常班次
                        ELSE IF @ClassType='B'                           -- 规律班次
                        BEGIN
                            IF ISNULL(@CurClassNo,'')<>@Class_No
                            BEGIN
                                EXEC @r=dbo.KQ_pd_SetRuleClassInfo @Class_No
                                IF @r=0 BEGIN SET @CurDateDT=@CurDateDT+1 CONTINUE END
                                SET @CurClassNo=@Class_No
                            END
                            EXEC dbo.KQ_pd_GetRuleClassNo @DayClassNo OUTPUT
                        END
                        ELSE                                             -- 自定义班次
                        BEGIN
                            SELECT @DayClassNo=ISNULL(LTRIM(RTRIM(Day_ClassNo)),'')
                              FROM KQ_DefineClassSub
                             WHERE Class_No=@Class_No AND Worktime_Date=@CurDate
                            IF @DayClassNo='' BEGIN SET @CurDateDT=@CurDateDT+1 CONTINUE END
                        END
                        EXEC dbo.KQ_pd_CalcOneDayFull @DayClassNo, @CurDate, @CurDateDT
                    END
                END
                SET @CurDateDT=@CurDateDT+1
            END
        END
        FETCH NEXT FROM cur_Person INTO @Person_ID,@Person_Name,@Class_No,
                @WorktimeMode,@OTMode,@RestMode,@RestDays,@OnWork,@OffWork,@IsOTWT,@IsHoliWT
    END
    CLOSE cur_Person DEALLOCATE cur_Person
    /*========== 5.保存结果 (fnSaveCalcResult, 支持历史表后缀) ==========*/
    SET @DailyTbl=QUOTENAME('KQ_Daily'+@TableSuffix)
    BEGIN TRY
        BEGIN TRAN
        SET @sql=N'DELETE FROM '+@DailyTbl+
                  N' WHERE Worktime_Date>=@d1 AND Worktime_Date<=@d2'+
                  N' AND Person_ID IN (SELECT Person_ID FROM #Person)'
        EXEC sp_executesql @sql, N'@d1 VARCHAR(10),@d2 VARCHAR(10)', @DateBgn, @DateEnd
        SET @sql=N'INSERT INTO '+@DailyTbl+N'(
 Person_ID,Worktime_Date,OfWeek,Class_No,Class_Data,Brush_Data,
 Sect1_InFact,Sect1_OutFact,Sect2_InFact,Sect2_OutFact,Sect3_InFact,Sect3_OutFact,
 Sect4_InFact,Sect4_OutFact,Sect5_InFact,Sect5_OutFact,
 Must_Work,Fact_Work,Absent_Work,Reason,Leave_Hour,Leave_Data,Leave_Name,
 Overtime_Hour,Overtime_Class,Late_Minute,Late_Data,Early_Minute,Early_Data)
 SELECT Person_ID,Worktime_Date,OfWeek,Class_No,Class_Data,Brush_Data,
 Sect1_InFact,Sect1_OutFact,Sect2_InFact,Sect2_OutFact,Sect3_InFact,Sect3_OutFact,
 Sect4_InFact,Sect4_OutFact,Sect5_InFact,Sect5_OutFact,
 Must_Work,Fact_Work,Absent_Work,Reason,Leave_Hour,Leave_Data,Leave_Name,
 Overtime_Hour,Overtime_Class,Late_Minute,Late_Data,Early_Minute,Early_Data
 FROM #Daily'
        EXEC(@sql)
        COMMIT
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT>0 ROLLBACK
        DECLARE @msg NVARCHAR(2000) SET @msg=ERROR_MESSAGE()
        RAISERROR(@msg,16,1)
    END CATCH
END
GO
/*===========================================================
  微信充值幂等与查询性能（V2/V3 共用）
  ST_SupplyFund.Out_Trade_No 用于「同一商户单号只入账一次」，
  唯一索引可从根本上防止异步通知与前端查询并发时重复加钱。
===========================================================*/
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ST_SupplyFund_Out_Trade_No' AND object_id = OBJECT_ID('ST_SupplyFund'))
   AND NOT EXISTS (SELECT Out_Trade_No FROM ST_SupplyFund WHERE Out_Trade_No IS NOT NULL GROUP BY Out_Trade_No HAVING COUNT(1) > 1)
BEGIN
    CREATE UNIQUE INDEX UX_ST_SupplyFund_Out_Trade_No ON ST_SupplyFund(Out_Trade_No) WHERE Out_Trade_No IS NOT NULL
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WX_RechargeLog_Out_Trade_No' AND object_id = OBJECT_ID('WX_RechargeLog'))
BEGIN
    CREATE INDEX IX_WX_RechargeLog_Out_Trade_No ON WX_RechargeLog(Out_Trade_No)
END
GO
/*===========================================================
  人脸通 BS：系统管理-组织与权限
  1) 只新增 BS_ 前缀对象与可空扩展列，不修改/删除 CS 既有结构
  2) 脚本幂等，可重复执行
  3) BS 菜单写入 ST_MenuInfo（System_No='BS'，Menu_ID 9000-9999 段）
===========================================================*/
/*---------- 12.3 新增可空列 ----------*/
IF COL_LENGTH('dbo.ST_UserInfo', 'BS_Dept_ID') IS NULL
    ALTER TABLE dbo.ST_UserInfo ADD BS_Dept_ID INT NULL;
IF COL_LENGTH('dbo.ST_UserInfo', 'BS_Fail_Count') IS NULL
    ALTER TABLE dbo.ST_UserInfo ADD BS_Fail_Count SMALLINT NULL;
IF COL_LENGTH('dbo.ST_UserInfo', 'BS_Lock_Until') IS NULL
    ALTER TABLE dbo.ST_UserInfo ADD BS_Lock_Until DATETIME NULL;
IF COL_LENGTH('dbo.ST_UserInfo', 'BS_Pwd_Update_Time') IS NULL
    ALTER TABLE dbo.ST_UserInfo ADD BS_Pwd_Update_Time DATETIME NULL;
IF COL_LENGTH('dbo.ST_UserInfo', 'BS_Last_Login_IP') IS NULL
    ALTER TABLE dbo.ST_UserInfo ADD BS_Last_Login_IP VARCHAR(45) NULL;
IF COL_LENGTH('dbo.ST_Department', 'BS_Parent_ID') IS NULL
    ALTER TABLE dbo.ST_Department ADD BS_Parent_ID INT NULL;
IF COL_LENGTH('dbo.ST_Department', 'BS_Level') IS NULL
    ALTER TABLE dbo.ST_Department ADD BS_Level TINYINT NULL;
IF COL_LENGTH('dbo.ST_Department', 'BS_Sort_No') IS NULL
    ALTER TABLE dbo.ST_Department ADD BS_Sort_No INT NULL;
IF COL_LENGTH('dbo.ST_Department', 'BS_Dept_Type') IS NULL
    ALTER TABLE dbo.ST_Department ADD BS_Dept_Type VARCHAR(20) NULL;
GO
/*---------- 12.2 新增 BS_ 表 ----------*/
IF OBJECT_ID('dbo.BS_RightCodeMap', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_RightCodeMap (
        ID_KEY INT IDENTITY NOT NULL,
        Menu_ID INT NOT NULL,
        Right_ID CHAR(1) NOT NULL,
        Permission_Code VARCHAR(64) NOT NULL,
        Api_Route VARCHAR(200) NULL,
        Remark VARCHAR(200) NULL,
        CONSTRAINT PK_BS_RightCodeMap PRIMARY KEY CLUSTERED (ID_KEY),
        CONSTRAINT UQ_BS_RightCodeMap_Menu_Right UNIQUE (Menu_ID, Right_ID)
    )
END
GO
IF OBJECT_ID('dbo.BS_UserDataScope', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_UserDataScope (
        User_No VARCHAR(20) NOT NULL,
        Scope_Type TINYINT NOT NULL CONSTRAINT DF_BS_UserDataScope_Type DEFAULT (3),
        Owner_Dept_ID INT NULL,
        Summary VARCHAR(200) NULL,
        Update_Time DATETIME NOT NULL CONSTRAINT DF_BS_UserDataScope_Time DEFAULT (GETDATE()),
        Update_User VARCHAR(20) NULL,
        CONSTRAINT PK_BS_UserDataScope PRIMARY KEY CLUSTERED (User_No)
    )
END
GO
IF OBJECT_ID('dbo.BS_UserMOCRight', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_UserMOCRight (
        User_No VARCHAR(20) NOT NULL,
        MOC_No VARCHAR(6) NOT NULL,
        Right_Level TINYINT NOT NULL CONSTRAINT DF_BS_UserMOCRight_Level DEFAULT (1),
        Update_Time DATETIME NOT NULL CONSTRAINT DF_BS_UserMOCRight_Time DEFAULT (GETDATE()),
        CONSTRAINT PK_BS_UserMOCRight PRIMARY KEY CLUSTERED (User_No, MOC_No)
    )
END
GO
IF OBJECT_ID('dbo.BS_UserSubSysRight', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_UserSubSysRight (
        User_No VARCHAR(20) NOT NULL,
        System_No VARCHAR(10) NOT NULL,
        Is_Allow BIT NOT NULL CONSTRAINT DF_BS_UserSubSysRight_Allow DEFAULT (1),
        Update_Time DATETIME NOT NULL CONSTRAINT DF_BS_UserSubSysRight_Time DEFAULT (GETDATE()),
        CONSTRAINT PK_BS_UserSubSysRight PRIMARY KEY CLUSTERED (User_No, System_No)
    )
END
GO
IF OBJECT_ID('dbo.BS_OperLog', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_OperLog (
        ID_KEY BIGINT IDENTITY NOT NULL,
        User_No VARCHAR(20) NULL,
        User_Name VARCHAR(20) NULL,
        Module VARCHAR(30) NOT NULL,
        Action VARCHAR(30) NOT NULL,
        Target VARCHAR(100) NULL,
        Target_Key VARCHAR(50) NULL,
        Before_Value NVARCHAR(MAX) NULL,
        After_Value NVARCHAR(MAX) NULL,
        IP VARCHAR(45) NULL,
        User_Agent VARCHAR(200) NULL,
        Result TINYINT NOT NULL CONSTRAINT DF_BS_OperLog_Result DEFAULT (0),
        Message VARCHAR(500) NULL,
        Trace_ID VARCHAR(36) NULL,
        Opt_Time DATETIME NOT NULL CONSTRAINT DF_BS_OperLog_Time DEFAULT (GETDATE()),
        CONSTRAINT PK_BS_OperLog PRIMARY KEY CLUSTERED (ID_KEY)
    )
END
GO
IF OBJECT_ID('dbo.BS_LoginLog', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_LoginLog (
        ID_KEY BIGINT IDENTITY NOT NULL,
        User_No VARCHAR(20) NULL,
        Login_Type VARCHAR(20) NOT NULL,
        Result TINYINT NOT NULL CONSTRAINT DF_BS_LoginLog_Result DEFAULT (0),
        Fail_Reason VARCHAR(100) NULL,
        IP VARCHAR(45) NULL,
        User_Agent VARCHAR(200) NULL,
        Login_Time DATETIME NOT NULL CONSTRAINT DF_BS_LoginLog_Time DEFAULT (GETDATE()),
        Logout_Time DATETIME NULL,
        Session_ID VARCHAR(36) NULL,
        CONSTRAINT PK_BS_LoginLog PRIMARY KEY CLUSTERED (ID_KEY)
    )
END
GO
IF OBJECT_ID('dbo.BS_SysConfig', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_SysConfig (
        Config_ID INT IDENTITY NOT NULL,
        Config_Key VARCHAR(64) NOT NULL,
        Config_Value NVARCHAR(500) NULL,
        Remark VARCHAR(200) NULL,
        Update_Time DATETIME NOT NULL CONSTRAINT DF_BS_SysConfig_Time DEFAULT (GETDATE()),
        CONSTRAINT PK_BS_SysConfig PRIMARY KEY CLUSTERED (Config_ID),
        CONSTRAINT UQ_BS_SysConfig_Key UNIQUE (Config_Key)
    )
END
GO
IF OBJECT_ID('dbo.BS_PwdHistory', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_PwdHistory (
        ID_KEY BIGINT IDENTITY NOT NULL,
        User_No VARCHAR(20) NOT NULL,
        Pwd_Cipher VARCHAR(200) NOT NULL,
        Create_Time DATETIME NOT NULL CONSTRAINT DF_BS_PwdHistory_Time DEFAULT (GETDATE()),
        CONSTRAINT PK_BS_PwdHistory PRIMARY KEY CLUSTERED (ID_KEY)
    )
END
GO
IF OBJECT_ID('dbo.BS_AuthToken', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_AuthToken (
        Token_ID VARCHAR(36) NOT NULL,
        User_No VARCHAR(20) NOT NULL,
        Token_Hash VARCHAR(128) NOT NULL,
        Expire_Time DATETIME NOT NULL,
        Revoked BIT NOT NULL CONSTRAINT DF_BS_AuthToken_Revoked DEFAULT (0),
        Client_Info VARCHAR(200) NULL,
        Create_Time DATETIME NOT NULL CONSTRAINT DF_BS_AuthToken_Time DEFAULT (GETDATE()),
        CONSTRAINT PK_BS_AuthToken PRIMARY KEY CLUSTERED (Token_ID)
    )
END
GO
/*---------- 12.4.1 业务模块开关（只新增表，不改 CS 的 ST_SubSystem / ST_SubSysRight） ----------*/
IF OBJECT_ID('dbo.BS_Module', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_Module (
        Module_Key VARCHAR(32) NOT NULL,
        Module_Name NVARCHAR(50) NOT NULL,
        Cs_System_No VARCHAR(10) NULL,
        Enabled BIT NOT NULL CONSTRAINT DF_BS_Module_Enabled DEFAULT (1),
        Is_Core BIT NOT NULL CONSTRAINT DF_BS_Module_Core DEFAULT (0),
        Sort_No INT NOT NULL CONSTRAINT DF_BS_Module_Sort DEFAULT (0),
        Remark NVARCHAR(200) NULL,
        Update_User VARCHAR(20) NULL,
        Update_Time DATETIME NOT NULL CONSTRAINT DF_BS_Module_Time DEFAULT (GETDATE()),
        CONSTRAINT PK_BS_Module PRIMARY KEY CLUSTERED (Module_Key)
    )
END
GO
INSERT INTO dbo.BS_Module (Module_Key, Module_Name, Cs_System_No, Enabled, Is_Core, Sort_No, Remark, Update_Time)
SELECT s.Module_Key, s.Module_Name, s.Cs_System_No, 1, s.Is_Core, s.Sort_No, s.Remark, GETDATE()
FROM (VALUES
    ('card',       N'卡务中心',  'ST', 1, 10, N'人员、组织、账户、卡与资金业务'),
    ('consume',    N'消费管理',  'SF', 0, 20, N'售饭与灵活消费'),
    ('attendance', N'考勤管理',  'KQ', 0, 30, N'考勤规则、排班与考勤数据'),
    ('access',     N'门禁管理',  'MJ', 0, 40, N'门禁权限、时段与开门记录'),
    ('meal',       N'订餐管理',  'DC', 0, 50, N'餐次、菜单与订餐'),
    ('visitor',    N'访客管理',  'FK', 0, 60, N'访客预约、登记与通行'),
    ('utility',    N'水控/巡更', 'SK', 0, 70, N'水控与巡更业务'),
    ('report',     N'报表中心',  'BS', 0, 80, N'跨模块综合报表'),
    ('system',     N'系统管理',  'BS', 1, 90, N'操作员、权限、参数与审计')
) AS s(Module_Key, Module_Name, Cs_System_No, Is_Core, Sort_No, Remark)
WHERE NOT EXISTS (SELECT 1 FROM dbo.BS_Module t WHERE t.Module_Key = s.Module_Key);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_Module_Enabled' AND object_id = OBJECT_ID('BS_Module'))
    CREATE INDEX IX_BS_Module_Enabled ON dbo.BS_Module (Enabled, Sort_No);
GO
/*---------- 12.5 索引补充 ----------*/
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_UserInfo_Dept' AND object_id = OBJECT_ID('ST_UserInfo'))
    CREATE INDEX IX_BS_UserInfo_Dept ON dbo.ST_UserInfo (BS_Dept_ID) INCLUDE (Role_No, Is_Del);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_RightCodeMap_Code' AND object_id = OBJECT_ID('BS_RightCodeMap'))
    CREATE INDEX IX_BS_RightCodeMap_Code ON dbo.BS_RightCodeMap (Permission_Code);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_UserMOCRight_MOC' AND object_id = OBJECT_ID('BS_UserMOCRight'))
    CREATE INDEX IX_BS_UserMOCRight_MOC ON dbo.BS_UserMOCRight (MOC_No) INCLUDE (Right_Level);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_UserSubSysRight_System' AND object_id = OBJECT_ID('BS_UserSubSysRight'))
    CREATE INDEX IX_BS_UserSubSysRight_System ON dbo.BS_UserSubSysRight (System_No) INCLUDE (Is_Allow);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_OperLog_Time' AND object_id = OBJECT_ID('BS_OperLog'))
    CREATE INDEX IX_BS_OperLog_Time ON dbo.BS_OperLog (Opt_Time DESC, User_No);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_LoginLog_Time' AND object_id = OBJECT_ID('BS_LoginLog'))
    CREATE INDEX IX_BS_LoginLog_Time ON dbo.BS_LoginLog (Login_Time DESC, User_No);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_PwdHistory_User' AND object_id = OBJECT_ID('BS_PwdHistory'))
    CREATE INDEX IX_BS_PwdHistory_User ON dbo.BS_PwdHistory (User_No, Create_Time DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_AuthToken_User' AND object_id = OBJECT_ID('BS_AuthToken'))
    CREATE INDEX IX_BS_AuthToken_User ON dbo.BS_AuthToken (User_No, Revoked, Expire_Time);
GO
/*---------- 12.6 初始化：子系统、BS 菜单、权限位、权限码映射、版本 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.ST_SubSystem WHERE System_No = 'BS')
    INSERT INTO dbo.ST_SubSystem (System_No, System_Name, System_ExeName, Index_No)
    VALUES ('BS', N'人脸通BS管理端', 'Web', 9);
GO
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 9000)
    INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
    VALUES (9000, 'BS', 'BS', N'人脸通BS', -1, 1, NULL, 100);
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 9009)
    INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
    VALUES (9009, 'BS', 'BS_SYSTEM', N'系统管理', 9000, 1, NULL, 9);
GO
DECLARE @Menus TABLE (
    Menu_ID INT NOT NULL,
    Menu_No VARCHAR(20) NOT NULL,
    Menu_Name NVARCHAR(20) NOT NULL,
    Form_Name VARCHAR(50) NOT NULL,
    Menu_Index TINYINT NOT NULL,
    Rights VARCHAR(10) NOT NULL
);
DECLARE @RightNames TABLE (Right_ID CHAR(1) PRIMARY KEY, Right_Name NVARCHAR(20), Suffix VARCHAR(20));
INSERT INTO @Menus (Menu_ID, Menu_No, Menu_Name, Form_Name, Menu_Index, Rights) VALUES
    (900901, 'BS_SYS_OPERATOR',     N'操作员管理',   '/system/operator',        1, '012357'),
    (900902, 'BS_SYS_ROLE',         N'角色管理',     '/system/role',            2, '012368'),
    (900903, 'BS_SYS_PERMISSION',   N'菜单与操作权限', '/system/permission',    3, '06'),
    (900904, 'BS_SYS_DEPTRIGHT',    N'部门数据权限', '/system/dept-right',      4, '06'),
    (900905, 'BS_SYS_DEVICERIGHT',  N'设备权限',     '/system/device-right',    5, '06'),
    (900906, 'BS_SYS_SUBSYSRIGHT',  N'子系统权限',   '/system/subsystem-right', 6, '06'),
    (900907, 'BS_SYS_CASHIERAUTH',  N'出纳授权管理', '/system/cashier-auth',    7, '06'),
    (900908, 'BS_SYS_MODULE',       N'模块启用',     '/system/module',          8, '02');
INSERT INTO @RightNames (Right_ID, Right_Name, Suffix) VALUES
    ('0', N'查看', 'view'),
    ('1', N'新增', 'create'),
    ('2', N'修改', 'update'),
    ('3', N'删除', 'delete'),
    ('5', N'重置密码', 'resetPwd'),
    ('6', N'分配权限', 'assign'),
    ('7', N'启停', 'status'),
    ('8', N'复制', 'copy');
DECLARE @MenuId INT, @MenuNo VARCHAR(20), @Rights VARCHAR(10), @RightId CHAR(1), @RightName NVARCHAR(20), @Suffix VARCHAR(20);
DECLARE @MenuName NVARCHAR(20), @FormName VARCHAR(50), @MenuIndex TINYINT;
DECLARE @Index INT, @Resource VARCHAR(30), @PermissionCode VARCHAR(64);
DECLARE menu_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT Menu_ID, Menu_No, Menu_Name, Form_Name, Menu_Index, Rights FROM @Menus;
OPEN menu_cursor;
FETCH NEXT FROM menu_cursor INTO @MenuId, @MenuNo, @MenuName, @FormName, @MenuIndex, @Rights;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = @MenuId)
        INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
        VALUES (@MenuId, 'BS', @MenuNo, @MenuName, 9009, 1, @FormName, @MenuIndex);
    SET @Index = 1;
    WHILE @Index <= LEN(@Rights)
    BEGIN
        SET @RightId = SUBSTRING(@Rights, @Index, 1);
        SELECT @RightName = Right_Name, @Suffix = Suffix FROM @RightNames WHERE Right_ID = @RightId;
        IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightValue WHERE Right_ID = @RightId AND Form_Name = @MenuNo)
            INSERT INTO dbo.ST_RightValue (Right_ID, Form_Name, Right_Name)
            VALUES (@RightId, @MenuNo, @RightName);
        SET @Index = @Index + 1;
    END
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID = @MenuId)
        INSERT INTO dbo.ST_RightInfo (Menu_ID, Form_Name, Right_Values, Remark)
        VALUES (@MenuId, @MenuNo, @Rights, N'BS页面权限位');
    ELSE
        UPDATE dbo.ST_RightInfo SET Right_Values = @Rights WHERE Menu_ID = @MenuId;
    SET @Resource = LOWER(SUBSTRING(@MenuNo, 8, 1)) + LOWER(SUBSTRING(@MenuNo, 9, 20));
    SET @Index = 1;
    WHILE @Index <= LEN(@Rights)
    BEGIN
        SET @RightId = SUBSTRING(@Rights, @Index, 1);
        SELECT @Suffix = Suffix FROM @RightNames WHERE Right_ID = @RightId;
        SET @PermissionCode = 'system:' + @Resource + ':' + @Suffix;
        IF NOT EXISTS (SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID = @MenuId AND Right_ID = @RightId)
            INSERT INTO dbo.BS_RightCodeMap (Menu_ID, Right_ID, Permission_Code, Api_Route, Remark)
            VALUES (@MenuId, @RightId, @PermissionCode, NULL, N'BS权限码映射');
        SET @Index = @Index + 1;
    END
    IF EXISTS (SELECT 1 FROM dbo.ST_RoleInfo WHERE Role_No = 'Administrators')
    BEGIN
        IF EXISTS (SELECT 1 FROM dbo.ST_RoleRight WHERE Role_No = 'Administrators' AND Menu_ID = @MenuId)
            UPDATE dbo.ST_RoleRight SET Right_Values = @Rights
            WHERE Role_No = 'Administrators' AND Menu_ID = @MenuId;
        ELSE
            INSERT INTO dbo.ST_RoleRight (Role_No, Menu_ID, Right_Values)
            VALUES ('Administrators', @MenuId, @Rights);
    END
    FETCH NEXT FROM menu_cursor INTO @MenuId, @MenuNo, @MenuName, @FormName, @MenuIndex, @Rights;
END
CLOSE menu_cursor;
DEALLOCATE menu_cursor;
GO
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Permission.Version')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Permission.Version', '1', N'权限版本，授权变更后自增');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Module.Version')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Module.Version', '1', N'模块开关版本，开关变更后自增');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Schema.Version')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Schema.Version', '1', N'BS结构版本');
GO
/* =====================================================================================
   13. 系统配置与安全审计（对应《系统配置与安全审计详细设计文档》第十三章）
   原则：只增不删；新增对象一律 BS_ 前缀；新增列可空或带默认值；脚本可重复执行。
   ===================================================================================== */
GO
/*---------- 13.1 ST_BlackPerson 新增审计列（可空，对 CS 透明） ----------*/
IF COL_LENGTH('dbo.ST_BlackPerson', 'BS_User_No') IS NULL
    ALTER TABLE dbo.ST_BlackPerson ADD BS_User_No VARCHAR(20) NULL;
IF COL_LENGTH('dbo.ST_BlackPerson', 'BS_Add_Time') IS NULL
    ALTER TABLE dbo.ST_BlackPerson ADD BS_Add_Time DATETIME NULL;
IF COL_LENGTH('dbo.ST_BlackPerson', 'BS_Release_User') IS NULL
    ALTER TABLE dbo.ST_BlackPerson ADD BS_Release_User VARCHAR(20) NULL;
IF COL_LENGTH('dbo.ST_BlackPerson', 'BS_Release_Time') IS NULL
    ALTER TABLE dbo.ST_BlackPerson ADD BS_Release_Time DATETIME NULL;
GO
/*---------- 13.2 新增表 ----------*/
IF OBJECT_ID('dbo.BS_ParamMeta', 'U') IS NULL
CREATE TABLE dbo.BS_ParamMeta (
    Meta_ID          INT IDENTITY NOT NULL,
    Scope            VARCHAR(10) NOT NULL,
    Param_Code       VARCHAR(40) NOT NULL,
    Param_Name       VARCHAR(100) NULL,
    Param_Type       VARCHAR(20) NOT NULL CONSTRAINT DF_BS_ParamMeta_Type DEFAULT ('string'),
    Param_Options    VARCHAR(500) NULL,
    Default_Value    VARCHAR(100) NULL,
    Min_Value        VARCHAR(50) NULL,
    Max_Value        VARCHAR(50) NULL,
    Group_Name       VARCHAR(50) NULL,
    Is_ReadOnly      BIT NOT NULL CONSTRAINT DF_BS_ParamMeta_ReadOnly DEFAULT (0),
    Restart_Required BIT NOT NULL CONSTRAINT DF_BS_ParamMeta_Restart DEFAULT (0),
    Remark           VARCHAR(200) NULL,
    Update_User      VARCHAR(20) NULL,
    Update_Time      DATETIME NOT NULL CONSTRAINT DF_BS_ParamMeta_Time DEFAULT (GETDATE()),
    CONSTRAINT PK_BS_ParamMeta PRIMARY KEY CLUSTERED (Meta_ID),
    CONSTRAINT UQ_BS_ParamMeta UNIQUE (Scope, Param_Code)
);
GO
/* BS_ParamMeta.Param_Code 扩容到 40：Backup.Path.Whitelist 等点分长编码超过 20 字符。
   新库建表时已是 VARCHAR(40)，此段仅对历史库生效。
   用固定约束名 UQ_BS_ParamMeta（建表时定义），不用动态 SQL/QUOTENAME——
   DbUpdater 拆批执行，动态 EXEC 拼接在部分兼容级别上会报“QUOTENAME 附近有语法错误”导致服务起不来。 */
IF EXISTS (
    SELECT 1 FROM sys.columns
    WHERE object_id = OBJECT_ID('dbo.BS_ParamMeta')
      AND name = 'Param_Code'
      AND max_length <= 20
)
BEGIN
    IF OBJECT_ID('dbo.UQ_BS_ParamMeta', 'UQ') IS NOT NULL
        ALTER TABLE dbo.BS_ParamMeta DROP CONSTRAINT UQ_BS_ParamMeta;
    ALTER TABLE dbo.BS_ParamMeta ALTER COLUMN Param_Code VARCHAR(40) NOT NULL;
    ALTER TABLE dbo.BS_ParamMeta ADD CONSTRAINT UQ_BS_ParamMeta UNIQUE (Scope, Param_Code);
END
GO
IF OBJECT_ID('dbo.BS_ParamBackup', 'U') IS NULL
CREATE TABLE dbo.BS_ParamBackup (
    Backup_ID     INT IDENTITY NOT NULL,
    Scope         VARCHAR(10) NOT NULL,
    Backup_Name   VARCHAR(100) NOT NULL,
    Snapshot_Json NVARCHAR(MAX) NOT NULL,
    Item_Count    INT NOT NULL CONSTRAINT DF_BS_ParamBackup_Count DEFAULT (0),
    Hash          VARCHAR(64) NULL,
    Create_User   VARCHAR(20) NULL,
    Create_Time   DATETIME NOT NULL CONSTRAINT DF_BS_ParamBackup_Time DEFAULT (GETDATE()),
    Remark        VARCHAR(200) NULL,
    CONSTRAINT PK_BS_ParamBackup PRIMARY KEY CLUSTERED (Backup_ID)
);
GO
IF OBJECT_ID('dbo.BS_IntegrationEndpoint', 'U') IS NULL
CREATE TABLE dbo.BS_IntegrationEndpoint (
    ID_KEY              INT IDENTITY NOT NULL,
    Endpoint_Code       VARCHAR(50) NOT NULL,
    Endpoint_Name       VARCHAR(100) NOT NULL,
    Endpoint_Type       VARCHAR(20) NOT NULL,
    Base_Url            VARCHAR(300) NULL,
    Auth_Mode           VARCHAR(20) NULL CONSTRAINT DF_BS_Endpoint_Auth DEFAULT ('none'),
    Config_Json         NVARCHAR(MAX) NULL,
    Secret_Cipher       NVARCHAR(MAX) NULL,
    Secret_Updated_Time DATETIME NULL,
    Timeout_Sec         INT NULL CONSTRAINT DF_BS_Endpoint_Timeout DEFAULT (15),
    Retry_Count         TINYINT NULL CONSTRAINT DF_BS_Endpoint_Retry DEFAULT (1),
    Is_Enabled          BIT NOT NULL CONSTRAINT DF_BS_Endpoint_Enabled DEFAULT (1),
    Health_Status       TINYINT NOT NULL CONSTRAINT DF_BS_Endpoint_Health DEFAULT (0),
    Last_Check_Time     DATETIME NULL,
    Last_Check_Message  VARCHAR(500) NULL,
    Sort_No             INT NULL,
    Update_User         VARCHAR(20) NULL,
    Update_Time         DATETIME NOT NULL CONSTRAINT DF_BS_Endpoint_Time DEFAULT (GETDATE()),
    CONSTRAINT PK_BS_IntegrationEndpoint PRIMARY KEY CLUSTERED (ID_KEY),
    CONSTRAINT UQ_BS_IntegrationEndpoint UNIQUE (Endpoint_Code)
);
GO
IF OBJECT_ID('dbo.BS_IntegrationSecretHistory', 'U') IS NULL
CREATE TABLE dbo.BS_IntegrationSecretHistory (
    ID_KEY        INT IDENTITY NOT NULL,
    Endpoint_Code VARCHAR(50) NOT NULL,
    Secret_Cipher NVARCHAR(MAX) NOT NULL,
    Change_Reason VARCHAR(200) NULL,
    Change_User   VARCHAR(20) NULL,
    Change_Time   DATETIME NOT NULL CONSTRAINT DF_BS_SecretHis_Time DEFAULT (GETDATE()),
    CONSTRAINT PK_BS_IntegrationSecretHistory PRIMARY KEY CLUSTERED (ID_KEY)
);
GO
IF OBJECT_ID('dbo.BS_SyncTask', 'U') IS NULL
CREATE TABLE dbo.BS_SyncTask (
    Task_ID       INT IDENTITY NOT NULL,
    Task_Code     VARCHAR(50) NOT NULL,
    Task_Name     VARCHAR(100) NOT NULL,
    Task_Type     VARCHAR(30) NOT NULL,
    Endpoint_Code VARCHAR(50) NULL,
    Direction     VARCHAR(10) NOT NULL CONSTRAINT DF_BS_SyncTask_Dir DEFAULT ('down'),
    Cron_Expr     VARCHAR(50) NULL,
    Batch_Size    INT NULL CONSTRAINT DF_BS_SyncTask_Batch DEFAULT (200),
    Timeout_Sec   INT NULL CONSTRAINT DF_BS_SyncTask_Timeout DEFAULT (60),
    Is_Enabled    BIT NOT NULL CONSTRAINT DF_BS_SyncTask_Enabled DEFAULT (1),
    Last_Run_Time DATETIME NULL,
    Last_Status   TINYINT NULL,
    Last_Message  VARCHAR(500) NULL,
    Next_Run_Time DATETIME NULL,
    Update_User   VARCHAR(20) NULL,
    Update_Time   DATETIME NOT NULL CONSTRAINT DF_BS_SyncTask_Time DEFAULT (GETDATE()),
    CONSTRAINT PK_BS_SyncTask PRIMARY KEY CLUSTERED (Task_ID),
    CONSTRAINT UQ_BS_SyncTask UNIQUE (Task_Code)
);
GO
IF OBJECT_ID('dbo.BS_SyncLog', 'U') IS NULL
CREATE TABLE dbo.BS_SyncLog (
    ID_KEY        BIGINT IDENTITY NOT NULL,
    Task_Code     VARCHAR(50) NULL,
    Sync_Type     VARCHAR(30) NOT NULL,
    Direction     VARCHAR(10) NULL,
    Target        VARCHAR(100) NULL,
    Target_Key    VARCHAR(50) NULL,
    Status        TINYINT NOT NULL CONSTRAINT DF_BS_SyncLog_Status DEFAULT (0),
    Message       VARCHAR(1000) NULL,
    Request_Body  NVARCHAR(MAX) NULL,
    Response_Body NVARCHAR(MAX) NULL,
    Retry_Count   INT NOT NULL CONSTRAINT DF_BS_SyncLog_Retry DEFAULT (0),
    Elapsed       INT NULL,
    Trace_ID      VARCHAR(36) NULL,
    Create_Time   DATETIME NOT NULL CONSTRAINT DF_BS_SyncLog_Time DEFAULT (GETDATE()),
    Finish_Time   DATETIME NULL,
    CONSTRAINT PK_BS_SyncLog PRIMARY KEY CLUSTERED (ID_KEY)
);
GO
IF OBJECT_ID('dbo.BS_MaintJob', 'U') IS NULL
CREATE TABLE dbo.BS_MaintJob (
    Job_ID        INT IDENTITY NOT NULL,
    Job_Type      VARCHAR(30) NOT NULL,
    Job_Name      VARCHAR(100) NOT NULL,
    Params_Json   NVARCHAR(MAX) NULL,
    Status        TINYINT NOT NULL CONSTRAINT DF_BS_MaintJob_Status DEFAULT (0),
    Progress      INT NOT NULL CONSTRAINT DF_BS_MaintJob_Progress DEFAULT (0),
    Message       VARCHAR(1000) NULL,
    Backup_Job_ID INT NULL,
    Create_User   VARCHAR(20) NULL,
    Create_Time   DATETIME NOT NULL CONSTRAINT DF_BS_MaintJob_Time DEFAULT (GETDATE()),
    Start_Time    DATETIME NULL,
    Finish_Time   DATETIME NULL,
    Trace_ID      VARCHAR(36) NULL,
    CONSTRAINT PK_BS_MaintJob PRIMARY KEY CLUSTERED (Job_ID)
);
GO
IF OBJECT_ID('dbo.BS_MaintLog', 'U') IS NULL
CREATE TABLE dbo.BS_MaintLog (
    ID_KEY   BIGINT IDENTITY NOT NULL,
    Job_ID   INT NOT NULL,
    Step     VARCHAR(100) NULL,
    Message  VARCHAR(1000) NULL,
    Affected INT NULL,
    Log_Time DATETIME NOT NULL CONSTRAINT DF_BS_MaintLog_Time DEFAULT (GETDATE()),
    CONSTRAINT PK_BS_MaintLog PRIMARY KEY CLUSTERED (ID_KEY)
);
GO
IF OBJECT_ID('dbo.BS_LogPolicy', 'U') IS NULL
CREATE TABLE dbo.BS_LogPolicy (
    Policy_ID         INT IDENTITY NOT NULL,
    Log_Type          VARCHAR(30) NOT NULL,
    Retain_Days       INT NOT NULL CONSTRAINT DF_BS_LogPolicy_Days DEFAULT (365),
    Archive_Enabled   BIT NOT NULL CONSTRAINT DF_BS_LogPolicy_Archive DEFAULT (1),
    Last_Archive_Time DATETIME NULL,
    Update_User       VARCHAR(20) NULL,
    Update_Time       DATETIME NOT NULL CONSTRAINT DF_BS_LogPolicy_Time DEFAULT (GETDATE()),
    CONSTRAINT PK_BS_LogPolicy PRIMARY KEY CLUSTERED (Policy_ID),
    CONSTRAINT UQ_BS_LogPolicy UNIQUE (Log_Type)
);
GO
IF OBJECT_ID('dbo.BS_OperLogArchive', 'U') IS NULL
CREATE TABLE dbo.BS_OperLogArchive (
    ID_KEY       BIGINT NOT NULL,
    User_No      VARCHAR(20) NULL,
    User_Name    VARCHAR(20) NULL,
    Module       VARCHAR(30) NOT NULL,
    Action       VARCHAR(30) NOT NULL,
    Target       VARCHAR(100) NULL,
    Target_Key   VARCHAR(50) NULL,
    Before_Value NVARCHAR(MAX) NULL,
    After_Value  NVARCHAR(MAX) NULL,
    IP           VARCHAR(45) NULL,
    User_Agent   VARCHAR(200) NULL,
    Result       TINYINT NOT NULL,
    Message      VARCHAR(500) NULL,
    Trace_ID     VARCHAR(36) NULL,
    Opt_Time     DATETIME NOT NULL,
    Archive_Time DATETIME NOT NULL CONSTRAINT DF_BS_OperLogArc_Time DEFAULT (GETDATE()),
    CONSTRAINT PK_BS_OperLogArchive PRIMARY KEY CLUSTERED (ID_KEY, Archive_Time)
);
GO
IF OBJECT_ID('dbo.BS_LoginLogArchive', 'U') IS NULL
CREATE TABLE dbo.BS_LoginLogArchive (
    ID_KEY       BIGINT NOT NULL,
    User_No      VARCHAR(20) NULL,
    Login_Type   VARCHAR(20) NOT NULL,
    Result       TINYINT NOT NULL,
    Fail_Reason  VARCHAR(100) NULL,
    IP           VARCHAR(45) NULL,
    User_Agent   VARCHAR(200) NULL,
    Login_Time   DATETIME NOT NULL,
    Logout_Time  DATETIME NULL,
    Session_ID   VARCHAR(36) NULL,
    Archive_Time DATETIME NOT NULL CONSTRAINT DF_BS_LoginLogArc_Time DEFAULT (GETDATE()),
    CONSTRAINT PK_BS_LoginLogArchive PRIMARY KEY CLUSTERED (ID_KEY, Archive_Time)
);
GO
/*---------- 13.3 索引补充（全部 IX_BS_ 前缀，避免与 CS 索引重名） ----------*/
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ST_SysParam_Code')
    CREATE INDEX IX_BS_ST_SysParam_Code ON dbo.ST_SysParam (Param_Code);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ST_Dictionary_Table')
    CREATE INDEX IX_BS_ST_Dictionary_Table ON dbo.ST_Dictionary (Table_Name, Dict_Id);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ST_BlackPerson_Card')
    CREATE INDEX IX_BS_ST_BlackPerson_Card ON dbo.ST_BlackPerson (Card_No, Del_Date DESC);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ST_SysLog_Time')
    CREATE INDEX IX_BS_ST_SysLog_Time ON dbo.ST_SysLog (Opt_Time DESC) INCLUDE (User_Name, System_No);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ST_SysLog_User')
    CREATE INDEX IX_BS_ST_SysLog_User ON dbo.ST_SysLog (User_Name, Opt_Time DESC);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ST_OptLog_Time')
    CREATE INDEX IX_BS_ST_OptLog_Time ON dbo.ST_OptLog (Opt_Time DESC) INCLUDE (User_Name, System_No);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ST_OptLog_User')
    CREATE INDEX IX_BS_ST_OptLog_User ON dbo.ST_OptLog (User_Name, Opt_Time DESC);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ST_OptLog_Table')
    CREATE INDEX IX_BS_ST_OptLog_Table ON dbo.ST_OptLog (Opt_Table, Opt_Time DESC);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_moc_upload_name_log_Time')
    CREATE INDEX IX_BS_moc_upload_name_log_Time ON dbo.st_moc_upload_name_log (upload_time DESC, state);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_WX_ApiLog_Time')
    CREATE INDEX IX_BS_WX_ApiLog_Time ON dbo.WX_ApiLog (Create_Time DESC, Success);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_DC_OrderDataLog_Time')
    CREATE INDEX IX_BS_DC_OrderDataLog_Time ON dbo.DC_OrderDataLog (Order_Time DESC);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ST_TrafficLog2201_Time')
    CREATE INDEX IX_BS_ST_TrafficLog2201_Time ON dbo.ST_TrafficLog2201 (Create_Date DESC);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_XF_CollectLog_Time')
    CREATE INDEX IX_BS_XF_CollectLog_Time ON dbo.XF_CollectLog (Log_DateTime DESC);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_SyncLog_Time')
    CREATE INDEX IX_BS_SyncLog_Time ON dbo.BS_SyncLog (Create_Time DESC, Status);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_SyncLog_Task')
    CREATE INDEX IX_BS_SyncLog_Task ON dbo.BS_SyncLog (Task_Code, Create_Time DESC);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_MaintJob_Status')
    CREATE INDEX IX_BS_MaintJob_Status ON dbo.BS_MaintJob (Status, Create_Time DESC);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_MaintLog_Job')
    CREATE INDEX IX_BS_MaintLog_Job ON dbo.BS_MaintLog (Job_ID, Log_Time);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_OperLog_Time')
    CREATE INDEX IX_BS_OperLog_Time ON dbo.BS_OperLog (Opt_Time DESC);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_LoginLog_Time')
    CREATE INDEX IX_BS_LoginLog_Time ON dbo.BS_LoginLog (Login_Time DESC, Result);
GO
/*---------- 13.4 参数元数据种子（第四章 ST 作用域参数） ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'SettleDate')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Remark)
    VALUES ('ST', 'SettleDate', N'财务结算日期', 'date', '2006-01-15', N'结算与清理', N'结算截止日期，不得晚于今天');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'ClearDate')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Remark)
    VALUES ('ST', 'ClearDate', N'数据清理日期', 'date', '2006-01-15', N'结算与清理', N'不得晚于结算日期');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'PERSON_VALIDTYPE')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('ST', 'PERSON_VALIDTYPE', N'人员验证方式', 'enum', N'1=黑名单验证;2=红名单验证', '1', N'消费', N'CS 存储过程 ST_pd_GetNameList：1=黑名单(挂失)，2=红名单；默认 1');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'COM')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Restart_Required, Remark)
    VALUES ('ST', 'COM', N'读卡器串口号', 'string', 'COM1', N'卡务', 1, N'格式 COM+数字，默认 COM1');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'MODE_SF')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Restart_Required, Remark)
    VALUES ('ST', 'MODE_SF', N'售饭消费模式集合', 'enumSet', '0;1;2;3;4;5;6;255', '0;1;2;3;4;5;6;255', N'消费', 1, N'变更将影响终端，需下发后生效');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'MODE_LH')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Restart_Required, Remark)
    VALUES ('ST', 'MODE_LH', N'灵活消费模式集合', 'enumSet', '2;3;4;5;6', '2;3;4;5;6', N'消费', 1, N'变更将影响终端，需下发后生效');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'IsPersonNoAsCardNo')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name)
    VALUES ('ST', 'IsPersonNoAsCardNo', N'用人员编号作卡号', 'bool', '0;1', '0', N'消费');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'SubsidyInterval')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Min_Value, Max_Value, Group_Name)
    VALUES ('ST', 'SubsidyInterval', N'补贴领取间隔(单位秒)', 'int', '60', '0', '1440', N'补贴');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'IsAutoReadID')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name)
    VALUES ('ST', 'IsAutoReadID', N'是否自动读卡', 'bool', '0;1', '1', N'卡务');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'ExpenseIntervalTime')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Min_Value, Max_Value, Group_Name)
    VALUES ('ST', 'ExpenseIntervalTime', N'两次消费间隔(秒)', 'int', '3', '0', '3600', N'消费');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'PeriodBalance')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Remark)
    VALUES ('ST', 'PeriodBalance', N'截止时间点余额', 'decimal', '0', N'结算与清理', N'余额口径阈值，非开关；CS 默认 0，用途待现场确认');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'ConsumeHasSubsidy')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name)
    VALUES ('ST', 'ConsumeHasSubsidy', N'未领补贴不可消费', 'bool', '0;1', '0', N'补贴');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'Repeat.BeginTime')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Group_Name, Remark)
    VALUES ('ST', 'Repeat.BeginTime', N'重复消费记录过滤起始时间', 'datetime', N'消费', N'初始化取最大消费时间，无默认值');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'Fake.BeginTime')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Group_Name, Remark)
    VALUES ('ST', 'Fake.BeginTime', N'假写卡消费记录过滤起始时间', 'datetime', N'消费', N'初始化取最大消费时间，无默认值');
/* BS 作用域参数（写入 BS_SysConfig，不进入 CS 参数表） */
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'BS' AND Param_Code = 'Session.TimeoutMin')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Min_Value, Max_Value, Group_Name, Restart_Required)
    VALUES ('BS', 'Session.TimeoutMin', N'会话超时(分钟)', 'int', '60', '5', '480', N'运行', 1);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'BS' AND Param_Code = 'Export.MaxRows')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Min_Value, Max_Value, Group_Name)
    VALUES ('BS', 'Export.MaxRows', N'导出上限行数', 'int', '50000', '1000', '200000', N'运行');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'BS' AND Param_Code = 'Log.RetainDays')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Min_Value, Max_Value, Group_Name)
    VALUES ('BS', 'Log.RetainDays', N'日志保留天数', 'int', '365', '30', '3650', N'运行');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'BS' AND Param_Code = 'Maintenance.Mode')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Restart_Required, Remark)
    VALUES ('BS', 'Maintenance.Mode', N'维护模式', 'bool', '0;1', '0', N'运行', 1, N'开启后除维护作业外写接口返回 40904，两小时后自动关闭');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'BS' AND Param_Code = 'Integration.Timeout')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Min_Value, Max_Value, Group_Name)
    VALUES ('BS', 'Integration.Timeout', N'集成接口超时(秒)', 'int', '15', '1', '120', N'运行');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'BS' AND Param_Code = 'Backup.Path.Whitelist')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Remark)
    VALUES ('BS', 'Backup.Path.Whitelist', N'备份路径白名单', 'string', 'D:\Backup;E:\Backup;C:\Backup;\\', N'备份', N'分号分隔的路径前缀，备份目标必须命中其一；留空则回退系统临时目录');
GO
/*===========================================================================
 13.4b 参数元数据补充登记（系统参数分组与名称，2026-11-18）
 原则：只动 BS_ParamMeta（BS 自有表），不改任何 CS 物理表的 Param_Name。
 幂等：全部使用 IF NOT EXISTS 插入，不含任何 UPDATE；
       需修正名称/选项的参数已直接合并进 13.4 原始种子，避免与已存在行冲突。
 说明：Param_Options 支持「值=标签」格式，前端按等号拆分显示中文标签，
       无等号时按裸值显示，保持对既有 0;1;2;3 的兼容。
===========================================================================*/
/*---------- 一、新增参数元数据：ST 作用域 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'CORP_NAME')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Group_Name, Remark)
    VALUES ('ST', 'CORP_NAME', N'公司名称', 'string', N'基础', N'实际存储于 ST_SysParam，由 XG 初始化脚本写入');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'LastBackupFileDir')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Group_Name, Remark)
    VALUES ('ST', 'LastBackupFileDir', N'上次备份备份数据库时的路径', 'string', N'结算与清理', N'标准脚本未预置，如现场库无此编码仅显示不保存');
/*---------- 二、新增参数元数据：DC 订餐作用域（物理表 ST_SysParam，前缀 DC.） ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'DC' AND Param_Code = 'DC.Solution')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('DC', 'DC.Solution', N'订餐模式', 'enum', N'0=消费扣款;1=订餐扣款', '0', N'订餐', N'CS 默认 0');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'DC' AND Param_Code = 'DC.IsUseMOCAsMDC')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('DC', 'DC.IsUseMOCAsMDC', N'实时通讯下，用普通IC卡消费机作为订餐机', 'bool', N'0;1', '0', N'订餐', N'CS 默认 0');
/*---------- 三、新增参数元数据：MJ 门禁作用域（均在 MJ_SysParam 中已核实） ----------*/
-- 门禁数据清理
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'ABNORM_DAYS')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'ABNORM_DAYS', N'异常刷卡保留天数', 'int', '15', N'门禁数据清理', NULL);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'ALARM_DAYS')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'ALARM_DAYS', N'报警事件保留天数', 'int', '15', N'门禁数据清理', NULL);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'CLEAR_DATE')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'CLEAR_DATE', N'清理过期数据起始日期', 'date', '2006-07-15', N'门禁数据清理', N'与 XG 作用域同名参数分开登记');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'CLEAR_DAYS')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'CLEAR_DAYS', N'清理数据保留天数', 'int', '30', N'门禁数据清理', NULL);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'IS_AUTOCLEAR')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'IS_AUTOCLEAR', N'是否自动清理过期数据', 'bool', N'0;1', '0', N'门禁数据清理', NULL);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'NORMAL_DAYS')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'NORMAL_DAYS', N'正常刷卡保留天数', 'int', '7', N'门禁数据清理', NULL);
-- 门禁服务器
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'ACSPORT')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'ACSPORT', N'门禁服务器通讯端口', 'int', '4003', N'门禁服务器', NULL);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'ACSSERVER')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'ACSSERVER', N'门禁服务器地址', 'string', '127.0.0.1', N'门禁服务器', NULL);
-- 门禁参数
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'DVSPhotoStoreDir')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Group_Name, Remark)
    VALUES ('MJ', 'DVSPhotoStoreDir', N'DVS联动拍照图片存储位置', 'string', N'门禁参数', N'CS 默认值为空');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'CARDTOWIGAND26')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'CARDTOWIGAND26', N'是否需要将卡号转换为微耕26格式', 'bool', N'0;1', '0', N'门禁参数', NULL);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'ISUSECARD_SN')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'ISUSECARD_SN', N'是否采用IC卡序列号做门禁卡号', 'bool', N'0;1', '0', N'门禁参数', NULL);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'LAST_READCARD')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Group_Name, Remark)
    VALUES ('MJ', 'LAST_READCARD', N'最后一次门禁读头读到的卡号', 'string', N'门禁参数', NULL);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'PHOTO_DOORIN')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'PHOTO_DOORIN', N'进门是否显示照片', 'bool', N'0;1', '1', N'门禁参数', NULL);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'PHOTO_DOOROUT')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'PHOTO_DOOROUT', N'出门是否显示照片', 'bool', N'0;1', '1', N'门禁参数', NULL);
/*---------- 四、不登记的编码（已核对 CS 4.2.1 脚本，避免页面显示但保存报 40903） ----------
  Is_APB / Is_HiddenBack / CANOFFLINE：在 MJ_ExtendFunc 或 ST_MenuInfo 中，属功能开关/菜单，非 MJ_SysParam 参数。
  CABINET_URL / HasSencondPrice / IDCardLen / IsCheckCodeOnNew / gIsNoUseSmall /
  gIsWritePersonName / CtrlExt / PICSAVEPATH / SYS.ServicePhone / SYS.ServiceTime /
  SYS.ServiceWindow：标准脚本未找到，可能来自现场定制库；请先现场核实再手工补登。
  「子系统代码+CODE」类注册码：按前缀规则动态识别，不逐条登记。
  分组「未分组」保留不变，代表尚未登记元数据，与「其它」语义不同。
===========================================================================*/
GO
/*===========================================================================
 13.4c 参数元数据补充登记（26 条复核，2026-11-18）
 原则：只动 BS_ParamMeta，全部 IF NOT EXISTS 插入，不含 UPDATE。
 说明：参数列表以 CS 物理参数表为准（LoadScope 从 {ScopeDef.Table} 取行），
       元数据只补名称/分组/类型。标准脚本未预置的编码，现场库有才显示，
       现场库无则不会出现，登记无副作用。
===========================================================================*/
/*---------- 一、公共与卡务（ST，物理表 ST_SysParam） ----------*/
-- 智能柜系统首页
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'CABINET_URL')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Group_Name, Remark)
    VALUES ('ST', 'CABINET_URL', N'智能柜系统首页', 'string', N'基础', N'标准脚本未预置，现场库有此编码时才显示');
-- 是否有二次单价
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'HasSencondPrice')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('ST', 'HasSencondPrice', N'是否有二次单价', 'bool', N'0;1', '0', N'消费', N'标准脚本未预置，现场库有此编码时才显示');
-- ID 读卡位数
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'IDCardLen')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Default_Value, Group_Name, Remark)
    VALUES ('ST', 'IDCardLen', N'ID读卡位数', 'int', '18', N'卡务', N'标准脚本未预置，现场库有此编码时才显示');
-- 发新卡时是否检查公司加密值
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'IsCheckCodeOnNew')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('ST', 'IsCheckCodeOnNew', N'发新卡时是否检查公司加密值', 'bool', N'0;1', '0', N'卡务', N'标准脚本未预置，现场库有此编码时才显示');
-- 是否不采用小金额扇区
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'gIsNoUseSmall')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('ST', 'gIsNoUseSmall', N'是否不采用小金额扇区(旧编码)', 'bool', N'0;1', '0', N'卡务', N'历史误登记：CS 真实编码为 IsNoUseSmall，此项仅现场库存在旧编码时才显示');
-- 是否写入人员姓名到 IC 卡中
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'gIsWritePersonName')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('ST', 'gIsWritePersonName', N'是否写入人员姓名到IC卡中(旧编码)', 'bool', N'0;1', '0', N'卡务', N'历史误登记：CS 真实编码为 IsWritePersonName，此项仅现场库存在旧编码时才显示');
/*---------- 二、单位与客服信息（ST，与 CORP_NAME 同组，解决分组割裂） ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'SYS.ServicePhone')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Group_Name, Remark)
    VALUES ('ST', 'SYS.ServicePhone', N'客服电话', 'string', N'基础', N'与 CORP_NAME 同组；标准脚本未预置');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'SYS.ServiceTime')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Group_Name, Remark)
    VALUES ('ST', 'SYS.ServiceTime', N'客服服务时间', 'string', N'基础', N'与 CORP_NAME 同组；标准脚本未预置');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'SYS.ServiceWindow')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Group_Name, Remark)
    VALUES ('ST', 'SYS.ServiceWindow', N'客服窗口', 'string', N'基础', N'与 CORP_NAME 同组；标准脚本未预置');
/*---------- 三、门禁参数（MJ，物理表 MJ_SysParam） ----------*/
-- 是否门禁一体机
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'CtrlExt')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'CtrlExt', N'是否门禁一体机', 'bool', N'0;1', '0', N'门禁参数', N'标准脚本未预置，现场库有此编码时才显示');
-- 防尾随（CS MJ_SysParam 原名「防尾随」，默认 1）
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'Is_APB')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'Is_APB', N'是否启用防尾随', 'bool', N'0;1', '1', N'门禁参数', N'CS MJ_SysParam 已有此编码（另在 MJ_ExtendFunc 有同名开关）');
-- 防潜回（CS MJ_SysParam 原名「防潜回」，默认 1）
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'Is_HiddenBack')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'Is_HiddenBack', N'是否启用防潜回', 'bool', N'0;1', '1', N'门禁参数', N'CS MJ_SysParam 已有此编码');
-- 脱机时是否允许开门
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'CANOFFLINE')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('MJ', 'CANOFFLINE', N'脱机时是否允许开门', 'bool', N'0;1', '0', N'门禁参数', N'标准脚本未预置，现场库有此编码时才显示');
-- 照片存储路径
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'MJ' AND Param_Code = 'PICSAVEPATH')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Group_Name, Remark)
    VALUES ('MJ', 'PICSAVEPATH', N'照片存储路径', 'string', N'门禁参数', N'标准脚本未预置，现场库有此编码时才显示');
/*---------- 四、子系统注册码（*_CODE）：由后端按前缀动态命名，不逐条登记 ----------
  后端 ParamsController.Merge / BsParamsController.Merge 增加兜底规则：
  Param_Code 以 _CODE 结尾且无元数据时，名称显示为「<子系统中文名>注册码」，
  分组归入「授权与注册」。例如 KQ_CODE -> 考勤注册码、MJ_CODE -> 门禁注册码。
  这样现场库新增子系统注册码时无需改种子数据。
===========================================================================*/
GO
/*---------- 13.4d 卡务类参数补充登记（CS 源码确认真实编码） ----------*/
/* IsNoUseSmall/IsWritePersonName/IsShowTakeAll 均为 ST_SysParam 中 Param_Code，
   源码 udmST.pas、uWriteCard.pas、uTakeFund.pas 通过 Param_Code 读取，归卡务组。 */
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'IsNoUseSmall')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('ST', 'IsNoUseSmall', N'是否不采用小金额扇区', 'bool', '0;1', '0', N'卡务', N'CS udmST.pas：Param_Code=IsNoUseSmall，1=不采用小金额扇区');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'IsWritePersonName')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('ST', 'IsWritePersonName', N'是否写入人员姓名', 'bool', '0;1', '0', N'卡务', N'CS uWriteCard.pas：Param_Name=IsWritePersonName，1=写姓名到IC卡');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_ParamMeta WHERE Scope = 'ST' AND Param_Code = 'IsShowTakeAll')
    INSERT INTO dbo.BS_ParamMeta (Scope, Param_Code, Param_Name, Param_Type, Param_Options, Default_Value, Group_Name, Remark)
    VALUES ('ST', 'IsShowTakeAll', N'是否显示全部取款', 'bool', '0;1', '0', N'卡务', N'CS uTakeFund.pas：IsShowTakeAll=1 时显示取款全部按钮');
/*---------- 13.5 集成端点、同步任务、日志策略种子 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.BS_IntegrationEndpoint WHERE Endpoint_Code = 'DB_MAIN')
    INSERT INTO dbo.BS_IntegrationEndpoint (Endpoint_Code, Endpoint_Name, Endpoint_Type, Auth_Mode, Sort_No)
    VALUES ('DB_MAIN', N'主数据库', 'database', 'basic', 1);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_IntegrationEndpoint WHERE Endpoint_Code = 'MOC_API')
    INSERT INTO dbo.BS_IntegrationEndpoint (Endpoint_Code, Endpoint_Name, Endpoint_Type, Auth_Mode, Sort_No)
    VALUES ('MOC_API', N'5501 设备接口服务', 'http', 'none', 2);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_IntegrationEndpoint WHERE Endpoint_Code = 'MOC_SVR')
    INSERT INTO dbo.BS_IntegrationEndpoint (Endpoint_Code, Endpoint_Name, Endpoint_Type, Auth_Mode, Sort_No)
    VALUES ('MOC_SVR', N'消费与考勤服务', 'http', 'basic', 3);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_IntegrationEndpoint WHERE Endpoint_Code = 'MOC_WS')
    INSERT INTO dbo.BS_IntegrationEndpoint (Endpoint_Code, Endpoint_Name, Endpoint_Type, Auth_Mode, Sort_No)
    VALUES ('MOC_WS', N'设备 WebSocket', 'http', 'none', 4);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_IntegrationEndpoint WHERE Endpoint_Code = 'WX_MP')
    INSERT INTO dbo.BS_IntegrationEndpoint (Endpoint_Code, Endpoint_Name, Endpoint_Type, Auth_Mode, Sort_No)
    VALUES ('WX_MP', N'微信公众号', 'wechat', 'oauth', 5);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_IntegrationEndpoint WHERE Endpoint_Code = 'WX_MINI')
    INSERT INTO dbo.BS_IntegrationEndpoint (Endpoint_Code, Endpoint_Name, Endpoint_Type, Auth_Mode, Sort_No)
    VALUES ('WX_MINI', N'微信小程序', 'wechat', 'oauth', 6);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_IntegrationEndpoint WHERE Endpoint_Code = 'WX_PAY')
    INSERT INTO dbo.BS_IntegrationEndpoint (Endpoint_Code, Endpoint_Name, Endpoint_Type, Auth_Mode, Sort_No)
    VALUES ('WX_PAY', N'微信支付', 'payment', 'cert', 7);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_IntegrationEndpoint WHERE Endpoint_Code = 'ALI_SMS')
    INSERT INTO dbo.BS_IntegrationEndpoint (Endpoint_Code, Endpoint_Name, Endpoint_Type, Auth_Mode, Sort_No)
    VALUES ('ALI_SMS', N'阿里云短信', 'sms', 'apikey', 8);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_IntegrationEndpoint WHERE Endpoint_Code = 'VISITOR_QR')
    INSERT INTO dbo.BS_IntegrationEndpoint (Endpoint_Code, Endpoint_Name, Endpoint_Type, Auth_Mode, Sort_No)
    VALUES ('VISITOR_QR', N'访客二维码', 'http', 'sign', 9);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_IntegrationEndpoint WHERE Endpoint_Code = 'ST_API')
    INSERT INTO dbo.BS_IntegrationEndpoint (Endpoint_Code, Endpoint_Name, Endpoint_Type, Auth_Mode, Sort_No)
    VALUES ('ST_API', N'对外标准接口', 'http', 'apikey', 10);
GO
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SyncTask WHERE Task_Code = 'PERSON_NAME_DOWN')
    INSERT INTO dbo.BS_SyncTask (Task_Code, Task_Name, Task_Type, Endpoint_Code, Direction, Batch_Size)
    VALUES ('PERSON_NAME_DOWN', N'人员名单下发', 'person', 'MOC_API', 'down', 200);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SyncTask WHERE Task_Code = 'CARD_INFO_DOWN')
    INSERT INTO dbo.BS_SyncTask (Task_Code, Task_Name, Task_Type, Endpoint_Code, Direction, Batch_Size)
    VALUES ('CARD_INFO_DOWN', N'卡信息下发', 'card', 'MOC_API', 'down', 200);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SyncTask WHERE Task_Code = 'FACE_INDEX_DOWN')
    INSERT INTO dbo.BS_SyncTask (Task_Code, Task_Name, Task_Type, Endpoint_Code, Direction, Batch_Size)
    VALUES ('FACE_INDEX_DOWN', N'人脸特征索引下发', 'face', 'MOC_API', 'down', 100);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SyncTask WHERE Task_Code = 'ACCESS_RIGHT_DOWN')
    INSERT INTO dbo.BS_SyncTask (Task_Code, Task_Name, Task_Type, Endpoint_Code, Direction, Batch_Size)
    VALUES ('ACCESS_RIGHT_DOWN', N'门禁权限下发', 'access', 'MOC_API', 'down', 200);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SyncTask WHERE Task_Code = 'CONSUME_UP')
    INSERT INTO dbo.BS_SyncTask (Task_Code, Task_Name, Task_Type, Endpoint_Code, Direction, Batch_Size)
    VALUES ('CONSUME_UP', N'消费流水采集', 'person', 'MOC_SVR', 'up', 500);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SyncTask WHERE Task_Code = 'ATTENDANCE_UP')
    INSERT INTO dbo.BS_SyncTask (Task_Code, Task_Name, Task_Type, Endpoint_Code, Direction, Batch_Size)
    VALUES ('ATTENDANCE_UP', N'考勤流水采集', 'attendance', 'MOC_SVR', 'up', 500);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SyncTask WHERE Task_Code = 'ORDER_DOWN')
    INSERT INTO dbo.BS_SyncTask (Task_Code, Task_Name, Task_Type, Endpoint_Code, Direction, Batch_Size)
    VALUES ('ORDER_DOWN', N'订餐订单下发', 'order', 'MOC_API', 'down', 200);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SyncTask WHERE Task_Code = 'WX_RECONCILE')
    INSERT INTO dbo.BS_SyncTask (Task_Code, Task_Name, Task_Type, Endpoint_Code, Direction, Batch_Size)
    VALUES ('WX_RECONCILE', N'微信订单对账', 'wechat', 'WX_PAY', 'up', 100);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SyncTask WHERE Task_Code = 'SMS_SEND')
    INSERT INTO dbo.BS_SyncTask (Task_Code, Task_Name, Task_Type, Endpoint_Code, Direction, Batch_Size)
    VALUES ('SMS_SEND', N'短信发送', 'sms', 'ALI_SMS', 'down', 100);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SyncTask WHERE Task_Code = 'LOG_ARCHIVE')
    INSERT INTO dbo.BS_SyncTask (Task_Code, Task_Name, Task_Type, Endpoint_Code, Direction, Batch_Size)
    VALUES ('LOG_ARCHIVE', N'日志归档', 'system', 'DB_MAIN', 'up', 500);
GO
-- 迁移：历史库的 LOG_ARCHIVE 未绑定端点，补挂到 DB_MAIN，使其能在"接口与集成"页显示并执行。
-- 仅补 Endpoint_Code IS NULL 的记录，不覆盖现场已绑定的值；可反复执行。
UPDATE dbo.BS_SyncTask
   SET Endpoint_Code = 'DB_MAIN', Update_Time = GETDATE()
 WHERE Task_Code = 'LOG_ARCHIVE' AND Endpoint_Code IS NULL;
GO
IF NOT EXISTS (SELECT 1 FROM dbo.BS_LogPolicy WHERE Log_Type = 'OPER')
    INSERT INTO dbo.BS_LogPolicy (Log_Type, Retain_Days, Archive_Enabled) VALUES ('OPER', 1095, 1);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_LogPolicy WHERE Log_Type = 'LOGIN')
    INSERT INTO dbo.BS_LogPolicy (Log_Type, Retain_Days, Archive_Enabled) VALUES ('LOGIN', 365, 1);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_LogPolicy WHERE Log_Type = 'SYNC')
    INSERT INTO dbo.BS_LogPolicy (Log_Type, Retain_Days, Archive_Enabled) VALUES ('SYNC', 180, 1);
IF NOT EXISTS (SELECT 1 FROM dbo.BS_LogPolicy WHERE Log_Type = 'SYSTEM')
    INSERT INTO dbo.BS_LogPolicy (Log_Type, Retain_Days, Archive_Enabled) VALUES ('SYSTEM', 365, 1);
GO
/*---------- 13.6 菜单、权限位、权限码映射 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 900910)
    INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
    VALUES (900910, 'BS', 'BS_SYSCONFIG', N'系统配置', 9009, 1, NULL, 10);
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 900920)
    INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
    VALUES (900920, 'BS', 'BS_SECAUDIT', N'安全审计', 9009, 1, NULL, 11);
GO
DECLARE @Pages TABLE (
    Menu_ID    INT NOT NULL,
    Menu_No    VARCHAR(20) NOT NULL,
    Menu_Name  NVARCHAR(20) NOT NULL,
    Form_Name  VARCHAR(50) NOT NULL,
    Parent_ID  INT NOT NULL,
    Menu_Index TINYINT NOT NULL
);
INSERT INTO @Pages (Menu_ID, Menu_No, Menu_Name, Form_Name, Parent_ID, Menu_Index) VALUES
    (900911, 'BS_SYS_PARAM',       N'系统参数',   '/system/param',       900910, 1),
    (900912, 'BS_SYS_DICT',        N'数据字典',   '/system/dict',        900910, 2),
    (900913, 'BS_SYS_INTEGRATION', N'接口与集成', '/system/integration', 900910, 3),
    (900914, 'BS_SYS_MAINTAIN',    N'数据维护',   '/system/maintain',    900910, 4),
    (900915, 'BS_SYS_BLACKLIST',   N'黑名单管理', '/system/blacklist',   900910, 5),
    (900921, 'BS_LOG_SYSTEM',      N'系统日志',   '/system/log/system',  900920, 1),
    (900922, 'BS_LOG_LOGIN',       N'登录日志',   '/system/log/login',   900920, 2),
    (900923, 'BS_LOG_OPER',        N'操作审计',   '/system/log/oper',    900920, 3),
    (900924, 'BS_LOG_SYNC',        N'同步日志',   '/system/log/sync',    900920, 4);
DECLARE @PageRights TABLE (
    Menu_ID         INT NOT NULL,
    Right_ID        CHAR(1) NOT NULL,
    Right_Name      NVARCHAR(20) NOT NULL,
    Permission_Code VARCHAR(64) NOT NULL,
    Sort_No         TINYINT NOT NULL
);
INSERT INTO @PageRights (Menu_ID, Right_ID, Right_Name, Permission_Code, Sort_No) VALUES
    (900911, '0', N'查看',     'system:param:view',    1),
    (900911, '2', N'修改',     'system:param:update',  2),
    (900911, '6', N'备份',     'system:param:backup',  3),
    (900911, '7', N'恢复默认', 'system:param:restore', 4),
    (900911, '8', N'导入',     'system:param:import',  5),
    (900911, '4', N'导出',     'system:param:export',  6),
    (900912, '0', N'查看',     'system:dict:view',     1),
    (900912, '1', N'新增',     'system:dict:create',   2),
    (900912, '2', N'修改',     'system:dict:update',   3),
    (900912, '3', N'删除',     'system:dict:delete',   4),
    (900912, '9', N'同步',     'system:dict:sync',     5),
    (900912, '4', N'导出',     'system:dict:export',   6),
    (900913, '0', N'查看',     'system:integration:view',   1),
    (900913, '2', N'修改',     'system:integration:update', 2),
    (900913, '5', N'连通测试', 'system:integration:test',   3),
    (900913, '7', N'启停',     'system:integration:toggle', 4),
    (900914, '0', N'查看',     'system:maintain:view',    1),
    (900914, '6', N'备份',     'system:maintain:backup',  2),
    (900914, '1', N'整理',     'system:maintain:rebuild', 3),
    (900914, '3', N'清理',     'system:maintain:cleanup', 4),
    (900914, '5', N'执行',     'system:maintain:execute', 5),
    (900915, '0', N'查看',     'system:blacklist:view',   1),
    (900915, '1', N'加入',     'system:blacklist:create', 2),
    (900915, '3', N'释放',     'system:blacklist:delete', 3),
    (900915, '4', N'导出',     'system:blacklist:export', 4),
    (900921, '0', N'查看',     'system:log:system',        1),
    (900921, '4', N'导出',     'system:log:system:export', 2),
    (900922, '0', N'查看',     'system:log:login',         1),
    (900922, '4', N'导出',     'system:log:login:export',  2),
    (900923, '0', N'查看',     'system:log:oper',          1),
    (900923, '4', N'导出',     'system:log:oper:export',   2),
    (900924, '0', N'查看',     'system:log:sync',          1),
    (900924, '4', N'导出',     'system:log:sync:export',   2),
    (900924, '5', N'重试',     'system:log:sync:retry',    3);
DECLARE @MenuId INT, @MenuNo VARCHAR(20), @MenuName NVARCHAR(20), @FormName VARCHAR(50), @Parent INT, @MenuIndex TINYINT;
DECLARE @RightId CHAR(1), @RightName NVARCHAR(20), @Code VARCHAR(64);
DECLARE @Rights VARCHAR(20);
DECLARE page_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT Menu_ID, Menu_No, Menu_Name, Form_Name, Parent_ID, Menu_Index FROM @Pages ORDER BY Menu_ID;
OPEN page_cursor;
FETCH NEXT FROM page_cursor INTO @MenuId, @MenuNo, @MenuName, @FormName, @Parent, @MenuIndex;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = @MenuId)
        INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
        VALUES (@MenuId, 'BS', @MenuNo, @MenuName, @Parent, 1, @FormName, @MenuIndex);
    SELECT @Rights = STUFF((
        SELECT ',' + Right_ID FROM @PageRights WHERE Menu_ID = @MenuId ORDER BY Right_ID FOR XML PATH('')
    ), 1, 1, '');
    SET @Rights = REPLACE(ISNULL(@Rights, ''), ',', '');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID = @MenuId)
        INSERT INTO dbo.ST_RightInfo (Menu_ID, Form_Name, Right_Values, Remark)
        VALUES (@MenuId, @MenuNo, @Rights, N'BS系统配置与安全审计权限位');
    ELSE
        UPDATE dbo.ST_RightInfo SET Right_Values = @Rights WHERE Menu_ID = @MenuId;
    DECLARE right_cursor CURSOR LOCAL FAST_FORWARD FOR
        SELECT Right_ID, Right_Name, Permission_Code FROM @PageRights WHERE Menu_ID = @MenuId ORDER BY Sort_No;
    OPEN right_cursor;
    FETCH NEXT FROM right_cursor INTO @RightId, @RightName, @Code;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightValue WHERE Right_ID = @RightId AND Form_Name = @MenuNo)
            INSERT INTO dbo.ST_RightValue (Right_ID, Form_Name, Right_Name)
            VALUES (@RightId, @MenuNo, @RightName);
        IF NOT EXISTS (SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID = @MenuId AND Right_ID = @RightId)
            INSERT INTO dbo.BS_RightCodeMap (Menu_ID, Right_ID, Permission_Code, Api_Route, Remark)
            VALUES (@MenuId, @RightId, @Code, NULL, N'BS系统配置与安全审计权限码');
        FETCH NEXT FROM right_cursor INTO @RightId, @RightName, @Code;
    END
    CLOSE right_cursor;
    DEALLOCATE right_cursor;
    IF EXISTS (SELECT 1 FROM dbo.ST_RoleInfo WHERE Role_No = 'Administrators')
    BEGIN
        IF EXISTS (SELECT 1 FROM dbo.ST_RoleRight WHERE Role_No = 'Administrators' AND Menu_ID = @MenuId)
            UPDATE dbo.ST_RoleRight SET Right_Values = @Rights
            WHERE Role_No = 'Administrators' AND Menu_ID = @MenuId;
        ELSE
            INSERT INTO dbo.ST_RoleRight (Role_No, Menu_ID, Right_Values)
            VALUES ('Administrators', @MenuId, @Rights);
    END
    FETCH NEXT FROM page_cursor INTO @MenuId, @MenuNo, @MenuName, @FormName, @Parent, @MenuIndex;
END
CLOSE page_cursor;
DEALLOCATE page_cursor;
GO
/*---------- 13.7 运行配置初始化 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Config.Version')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Config.Version', '1', N'系统配置版本，参数/字典/端点变更后自增');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Maintenance.Mode')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Maintenance.Mode', '0', N'维护模式：0 关闭、1 开启');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Maintenance.Mode.Until')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Maintenance.Mode.Until', '', N'维护模式自动关闭时间');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Backup.Path.Whitelist')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Backup.Path.Whitelist', 'D:\Backup;E:\Backup;C:\Backup;\\', N'备份目标路径白名单，分号分隔');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Config.CipherKey')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Config.CipherKey', '', N'集成密钥加密材料（Base64，优先取环境变量 BS_CONFIG_KEY）');
GO
/*=====================================================================
  14. 卡务中心-人员与组织：扩展表、索引、菜单与权限（可重复执行）
  依据《人脸通BS系统-卡务中心-人员与组织详细设计文档》第九章
  原则：只增不删，主数据仍写 CS 既有表，扩展信息写 BS_ 表
=====================================================================*/
/*---------- 14.1 新增表 ----------*/
IF OBJECT_ID('dbo.BS_PersonExt', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_PersonExt (
        Person_ID            INT NOT NULL,
        BS_Source            VARCHAR(20) NULL CONSTRAINT DF_BS_PersonExt_Source DEFAULT ('BS'),
        BS_Import_Batch      VARCHAR(36) NULL,
        BS_Face_Status       TINYINT NOT NULL CONSTRAINT DF_BS_PersonExt_Face DEFAULT (0),
        BS_Photo_Review_User VARCHAR(20) NULL,
        BS_Photo_Review_Time DATETIME NULL,
        BS_Photo_Review_Reason NVARCHAR(200) NULL,
        BS_Create_User       VARCHAR(20) NULL,
        BS_Create_Time       DATETIME NULL,
        BS_Update_User       VARCHAR(20) NULL,
        BS_Update_Time       DATETIME NULL,
        CONSTRAINT PK_BS_PersonExt PRIMARY KEY CLUSTERED (Person_ID)
    )
END
GO
/* 驳回原因：老库补列，可重复执行 */
IF COL_LENGTH('dbo.BS_PersonExt', 'BS_Photo_Review_Reason') IS NULL
    ALTER TABLE dbo.BS_PersonExt ADD BS_Photo_Review_Reason NVARCHAR(200) NULL;
GO
IF OBJECT_ID('dbo.BS_PhotoHistory', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_PhotoHistory (
        ID_KEY      BIGINT IDENTITY NOT NULL,
        Person_ID   INT NOT NULL,
        Photo       VARBINARY(MAX) NULL,
        Id_Photo    VARBINARY(MAX) NULL,
        Create_User VARCHAR(20) NULL,
        Create_Time DATETIME NOT NULL CONSTRAINT DF_BS_PhotoHistory_Time DEFAULT (GETDATE()),
        Remark      VARCHAR(200) NULL,
        CONSTRAINT PK_BS_PhotoHistory PRIMARY KEY CLUSTERED (ID_KEY)
    )
END
GO
IF OBJECT_ID('dbo.BS_ImportJob', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_ImportJob (
        Job_ID       BIGINT IDENTITY NOT NULL,
        Job_Type     VARCHAR(20) NOT NULL CONSTRAINT DF_BS_ImportJob_Type DEFAULT ('PERSON'),
        File_Name    VARCHAR(200) NULL,
        File_Hash    VARCHAR(64) NULL,
        Mode         VARCHAR(20) NULL CONSTRAINT DF_BS_ImportJob_Mode DEFAULT ('CREATE'),
        Status       TINYINT NOT NULL CONSTRAINT DF_BS_ImportJob_Status DEFAULT (0),
        Total_Rows   INT NOT NULL CONSTRAINT DF_BS_ImportJob_Total DEFAULT (0),
        Success_Rows INT NOT NULL CONSTRAINT DF_BS_ImportJob_Success DEFAULT (0),
        Fail_Rows    INT NOT NULL CONSTRAINT DF_BS_ImportJob_Fail DEFAULT (0),
        Skip_Rows    INT NOT NULL CONSTRAINT DF_BS_ImportJob_Skip DEFAULT (0),
        Options_Json NVARCHAR(MAX) NULL,
        Error_File   VARCHAR(300) NULL,
        Create_User  VARCHAR(20) NULL,
        Create_Time  DATETIME NOT NULL CONSTRAINT DF_BS_ImportJob_Time DEFAULT (GETDATE()),
        Finish_Time  DATETIME NULL,
        CONSTRAINT PK_BS_ImportJob PRIMARY KEY CLUSTERED (Job_ID)
    )
END
GO
IF OBJECT_ID('dbo.BS_ImportRow', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_ImportRow (
        ID_KEY        BIGINT IDENTITY NOT NULL,
        Job_ID        BIGINT NOT NULL,
        Row_No        INT NOT NULL,
        Person_No     VARCHAR(20) NULL,
        Card_No       VARCHAR(12) NULL,
        Person_Name   VARCHAR(20) NULL,
        Action        VARCHAR(20) NULL,
        Status        TINYINT NOT NULL CONSTRAINT DF_BS_ImportRow_Status DEFAULT (0),
        Error_Code    VARCHAR(20) NULL,
        Error_Message VARCHAR(500) NULL,
        Person_ID     INT NULL,
        Raw_Json      NVARCHAR(MAX) NULL,
        Create_Time   DATETIME NOT NULL CONSTRAINT DF_BS_ImportRow_Time DEFAULT (GETDATE()),
        CONSTRAINT PK_BS_ImportRow PRIMARY KEY CLUSTERED (ID_KEY)
    )
END
GO
/*---------- 14.2 索引补充 ----------*/
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ST_Person_Dept' AND object_id = OBJECT_ID('ST_Person'))
    CREATE INDEX IX_BS_ST_Person_Dept ON dbo.ST_Person (Dept_ID, Is_Del)
        INCLUDE (Person_No, Person_Name, Card_No, mobile);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ST_Person_Name' AND object_id = OBJECT_ID('ST_Person'))
    CREATE INDEX IX_BS_ST_Person_Name ON dbo.ST_Person (Person_Name);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ST_PersonPhoto_Update' AND object_id = OBJECT_ID('ST_PersonPhoto'))
    CREATE INDEX IX_BS_ST_PersonPhoto_Update ON dbo.ST_PersonPhoto (update_time DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ST_Dictionary_Table' AND object_id = OBJECT_ID('ST_Dictionary'))
    CREATE INDEX IX_BS_ST_Dictionary_Table ON dbo.ST_Dictionary (Table_Name, Dict_Id);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_PhotoHistory_Person' AND object_id = OBJECT_ID('BS_PhotoHistory'))
    CREATE INDEX IX_BS_PhotoHistory_Person ON dbo.BS_PhotoHistory (Person_ID, Create_Time DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ImportJob_Time' AND object_id = OBJECT_ID('BS_ImportJob'))
    CREATE INDEX IX_BS_ImportJob_Time ON dbo.BS_ImportJob (Create_Time DESC, Status);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ImportRow_Job' AND object_id = OBJECT_ID('BS_ImportRow'))
    CREATE INDEX IX_BS_ImportRow_Job ON dbo.BS_ImportRow (Job_ID, Status);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_PersonExt_Face' AND object_id = OBJECT_ID('BS_PersonExt'))
    CREATE INDEX IX_BS_PersonExt_Face ON dbo.BS_PersonExt (BS_Face_Status);
GO
/*---------- 14.3 卡务中心菜单 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 9001)
    INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
    VALUES (9001, 'BS', 'BS_CARD', N'卡务中心', 9000, 1, NULL, 10);
GO
DECLARE @CardPages TABLE (
    Menu_ID INT NOT NULL,
    Menu_No VARCHAR(20) NOT NULL,
    Menu_Name NVARCHAR(20) NOT NULL,
    Form_Name VARCHAR(50) NOT NULL,
    Menu_Index TINYINT NOT NULL
);
INSERT INTO @CardPages (Menu_ID, Menu_No, Menu_Name, Form_Name, Menu_Index) VALUES
    (910101, 'BS_CARD_PERSON', N'人员档案',      '/card/person', 1),
    (910102, 'BS_CARD_DEPT',   N'部门档案',      '/card/dept',   2),
    (910103, 'BS_CARD_CODE',   N'编码管理',      '/card/code',   3),
    (910104, 'BS_CARD_FACE',   N'人脸照片库',    '/card/face',   4),
    (910105, 'BS_CARD_IMPORT', N'人员导入导出',  '/card/import', 5);
INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
SELECT p.Menu_ID, 'BS', p.Menu_No, p.Menu_Name, 9001, 1, p.Form_Name, p.Menu_Index
  FROM @CardPages p
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo m WHERE m.Menu_ID = p.Menu_ID);
GO
/*---------- 14.4 权限位与权限码映射 ----------*/
DECLARE @CardRights TABLE (
    Menu_ID INT NOT NULL,
    Right_ID CHAR(1) NOT NULL,
    Right_Name NVARCHAR(20) NOT NULL,
    Permission_Code VARCHAR(64) NOT NULL,
    Sort_No TINYINT NOT NULL
);
INSERT INTO @CardRights (Menu_ID, Right_ID, Right_Name, Permission_Code, Sort_No) VALUES
    (9001,   '0', N'查看',     'card:view',                1),
    (910101, '0', N'查看',     'card:person:view',         1),
    (910101, '1', N'新增',     'card:person:create',       2),
    (910101, '2', N'修改',     'card:person:update',       3),
    (910101, '3', N'注销',     'card:person:delete',       4),
    (910101, '4', N'导出',     'card:person:export',       5),
    (910101, '5', N'照片维护', 'card:person:photo',        6),
    (910101, '6', N'敏感字段', 'card:person:sensitive',    7),
    (910102, '0', N'查看',     'card:dept:view',           1),
    (910102, '1', N'新增',     'card:dept:create',         2),
    (910102, '2', N'修改',     'card:dept:update',         3),
    (910102, '3', N'停用',     'card:dept:delete',         4),
    (910102, '4', N'导出',     'card:dept:export',         5),
    (910103, '0', N'查看',     'card:code:view',           1),
    (910103, '1', N'新增',     'card:code:create',         2),
    (910103, '2', N'修改',     'card:code:update',         3),
    (910103, '3', N'删除',     'card:code:delete',         4),
    (910104, '0', N'查看',     'card:face:view',           1),
    (910104, '1', N'上传',     'card:face:upload',         2),
    (910104, '2', N'审核',     'card:face:review',         3),
    (910104, '3', N'删除',     'card:face:delete',         4),
    (910104, '4', N'导出原图', 'card:face:export',         5),
    (910105, '0', N'查看',     'card:import:view',         1),
    (910105, '1', N'导入',     'card:import:import',       2),
    (910105, '2', N'导出',     'card:import:export',       3),
    (910105, '3', N'下载模板', 'card:import:template',     4),
    (910105, '4', N'失败重试', 'card:import:retry',        5);
DECLARE @MenuId INT, @MenuNo VARCHAR(20), @Rights VARCHAR(20);
DECLARE @RightId CHAR(1), @RightName NVARCHAR(20), @Code VARCHAR(64);
DECLARE right_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT Menu_ID, Right_ID, Right_Name, Permission_Code FROM @CardRights ORDER BY Menu_ID, Sort_No;
OPEN right_cursor;
FETCH NEXT FROM right_cursor INTO @MenuId, @RightId, @RightName, @Code;
WHILE @@FETCH_STATUS = 0
BEGIN
    SELECT @MenuNo = Menu_No FROM dbo.ST_MenuInfo WHERE Menu_ID = @MenuId;
    IF @MenuNo IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightValue WHERE Right_ID = @RightId AND Form_Name = @MenuNo)
            INSERT INTO dbo.ST_RightValue (Right_ID, Form_Name, Right_Name)
            VALUES (@RightId, @MenuNo, @RightName);
        IF NOT EXISTS (SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID = @MenuId AND Right_ID = @RightId)
            INSERT INTO dbo.BS_RightCodeMap (Menu_ID, Right_ID, Permission_Code, Api_Route, Remark)
            VALUES (@MenuId, @RightId, @Code, NULL, N'BS卡务中心人员与组织权限码');
    END
    FETCH NEXT FROM right_cursor INTO @MenuId, @RightId, @RightName, @Code;
END
CLOSE right_cursor;
DEALLOCATE right_cursor;
/* 汇总每个菜单的权限位字符串 */
UPDATE ri
   SET ri.Right_Values = x.Rights
  FROM dbo.ST_RightInfo ri
  JOIN (
        SELECT Menu_ID, STUFF((SELECT '' + r.Right_ID
                                 FROM @CardRights r
                                WHERE r.Menu_ID = c.Menu_ID
                                ORDER BY r.Right_ID
                                FOR XML PATH('')), 1, 0, '') AS Rights
          FROM @CardRights c
         GROUP BY c.Menu_ID
       ) x ON x.Menu_ID = ri.Menu_ID;
INSERT INTO dbo.ST_RightInfo (Menu_ID, Form_Name, Right_Values, Remark)
SELECT x.Menu_ID, m.Menu_No, x.Rights, N'BS卡务中心人员与组织权限位'
  FROM (
        SELECT Menu_ID, STUFF((SELECT '' + r.Right_ID
                                 FROM @CardRights r
                                WHERE r.Menu_ID = c.Menu_ID
                                ORDER BY r.Right_ID
                                FOR XML PATH('')), 1, 0, '') AS Rights
          FROM @CardRights c
         GROUP BY c.Menu_ID
       ) x
  JOIN dbo.ST_MenuInfo m ON m.Menu_ID = x.Menu_ID
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_RightInfo ri WHERE ri.Menu_ID = x.Menu_ID);
/* 管理员角色默认拥有全部卡务权限位 */
UPDATE rr
   SET rr.Right_Values = ri.Right_Values
  FROM dbo.ST_RoleRight rr
  JOIN dbo.ST_RightInfo ri ON ri.Menu_ID = rr.Menu_ID
 WHERE rr.Role_No = 'Administrators'
   AND ri.Menu_ID IN (9001, 910101, 910102, 910103, 910104, 910105)
   AND ISNULL(rr.Right_Values, '') <> ri.Right_Values;
INSERT INTO dbo.ST_RoleRight (Role_No, Menu_ID, Right_Values)
SELECT 'Administrators', ri.Menu_ID, ri.Right_Values
  FROM dbo.ST_RightInfo ri
 WHERE ri.Menu_ID IN (9001, 910101, 910102, 910103, 910104, 910105)
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_RoleRight rr WHERE rr.Role_No = 'Administrators' AND rr.Menu_ID = ri.Menu_ID);
GO
/*---------- 14.5 配置项 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'PersonNo.DefaultPrefix')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('PersonNo.DefaultPrefix', 'P', N'人员编号默认前缀，仅在库中无编号时使用');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'PersonNo.DefaultWidth')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('PersonNo.DefaultWidth', '6', N'人员编号数字位宽，仅在库中无编号时使用');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Dept.RootPrefix')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Dept.RootPrefix', '10', N'新增根部门编号前缀，留空则取现有最顶层编号前两位');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Face.DetectEnabled')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Face.DetectEnabled', '0', N'照片人脸检测开关：1 开启、0 关闭（关闭时仅做格式与尺寸校验）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Face.ImportZipLimitMb')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Face.ImportZipLimitMb', '100', N'照片批量导入 ZIP 包大小上限（MB）');
GO
/*==============================================================================
  第 15 节  卡务中心 - 账户与卡
  依据《人脸通BS系统-卡务中心-账户与卡详细设计文档》
  - 只增不删：不修改、不重命名、不删除 CS 既有对象
  - 权威数据仍写 ST_Card / ST_CardType / ST_CardInfo / ST_LockCard 等 CS 表
  - 本模块只新增 BS_CardExt（扩展状态）与 BS_CardLog（动作审计）两张表
  - 脚本幂等，可重复执行
==============================================================================*/
/*---------- 15.1 新增表 ----------*/
IF OBJECT_ID('dbo.BS_CardExt', 'U') IS NULL
    CREATE TABLE dbo.BS_CardExt (
        Person_ID           INT           NOT NULL,
        Card_No             VARCHAR(12)   NULL,
        Last_Op_Type        VARCHAR(20)   NULL,
        Last_Op_Time        DATETIME      NULL,
        Last_Op_User        VARCHAR(20)   NULL,
        Lock_Reason_Code    VARCHAR(20)   NULL,
        Lock_Reason_Text    VARCHAR(100)  NULL,
        Lock_Time           DATETIME      NULL,
        Pwd_Fail_Count      INT           NOT NULL CONSTRAINT DF_BS_CardExt_Fail DEFAULT (0),
        Pwd_Lock_Until      DATETIME      NULL,
        Is_System_Frozen    BIT           NOT NULL CONSTRAINT DF_BS_CardExt_SysFrozen DEFAULT (0),
        Remark              VARCHAR(200)  NULL,
        Create_Time         DATETIME      NOT NULL CONSTRAINT DF_BS_CardExt_Create DEFAULT (GETDATE()),
        Update_Time         DATETIME      NULL,
        CONSTRAINT PK_BS_CardExt PRIMARY KEY CLUSTERED (Person_ID ASC)
    );
GO
IF OBJECT_ID('dbo.BS_CardLog', 'U') IS NULL
    CREATE TABLE dbo.BS_CardLog (
        ID_KEY          BIGINT IDENTITY(1,1) NOT NULL,
        Person_ID       INT           NOT NULL,
        Card_No         VARCHAR(12)   NULL,
        New_Card_No     VARCHAR(12)   NULL,
        Op_Type         VARCHAR(20)   NOT NULL,
        Before_State    TINYINT       NULL,
        After_State     TINYINT       NULL,
        Amount_Balance  MONEY         NULL,
        Amount_Small    MONEY         NULL,
        Amount_Foregift MONEY         NULL,
        Amount_Charge   MONEY         NULL,
        Refund_Amount   MONEY         NULL,
        Modify_Fee      MONEY         NULL,
        Request_No      VARCHAR(40)   NULL,
        Source          VARCHAR(20)   NULL,
        Op_User         VARCHAR(20)   NOT NULL,
        Op_Time         DATETIME      NOT NULL CONSTRAINT DF_BS_CardLog_Time DEFAULT (GETDATE()),
        Client_IP       VARCHAR(50)   NULL,
        Remark          VARCHAR(200)  NULL,
        Ext1            VARCHAR(100)  NULL,
        Ext2            VARCHAR(100)  NULL,
        CONSTRAINT PK_BS_CardLog PRIMARY KEY CLUSTERED (ID_KEY ASC)
    );
GO
/*---------- 15.2 索引补充 ----------*/
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_CardLog_Person' AND object_id = OBJECT_ID('dbo.BS_CardLog'))
    CREATE INDEX IX_BS_CardLog_Person ON dbo.BS_CardLog (Person_ID ASC, Op_Time DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_CardLog_Type' AND object_id = OBJECT_ID('dbo.BS_CardLog'))
    CREATE INDEX IX_BS_CardLog_Type ON dbo.BS_CardLog (Op_Type ASC, Op_Time DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_CardLog_Request' AND object_id = OBJECT_ID('dbo.BS_CardLog'))
    CREATE UNIQUE INDEX IX_BS_CardLog_Request ON dbo.BS_CardLog (Request_No) WHERE Request_No IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_CardLog_CardNo' AND object_id = OBJECT_ID('dbo.BS_CardLog'))
    CREATE INDEX IX_BS_CardLog_CardNo ON dbo.BS_CardLog (Card_No);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_CardExt_CardNo' AND object_id = OBJECT_ID('dbo.BS_CardExt'))
    CREATE INDEX IX_BS_CardExt_CardNo ON dbo.BS_CardExt (Card_No);
GO
/* CS 既有表上的索引属于只增操作，不改变 CS 的读写语义 */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_LockCard_Person_Date' AND object_id = OBJECT_ID('dbo.ST_LockCard'))
    CREATE INDEX IX_ST_LockCard_Person_Date ON dbo.ST_LockCard (Person_ID ASC, Lock_Date DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_UnLockCard_Person_Date' AND object_id = OBJECT_ID('dbo.ST_UnLockCard'))
    CREATE INDEX IX_ST_UnLockCard_Person_Date ON dbo.ST_UnLockCard (Person_ID ASC, UnLock_Date DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_AlterCard_Person_Date' AND object_id = OBJECT_ID('dbo.ST_AlterCard'))
    CREATE INDEX IX_ST_AlterCard_Person_Date ON dbo.ST_AlterCard (Person_ID ASC, Alter_Date DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_DeleteCard_Person_Date' AND object_id = OBJECT_ID('dbo.ST_DeleteCard'))
    CREATE INDEX IX_ST_DeleteCard_Person_Date ON dbo.ST_DeleteCard (Person_ID ASC, Del_Date DESC);
GO
/*---------- 15.3 卡务中心-账户与卡 菜单 ----------*/
DECLARE @CardAcctPages TABLE (
    Menu_ID INT NOT NULL,
    Menu_No VARCHAR(20) NOT NULL,
    Menu_Name NVARCHAR(20) NOT NULL,
    Form_Name VARCHAR(50) NOT NULL,
    Menu_Index TINYINT NOT NULL
);
INSERT INTO @CardAcctPages (Menu_ID, Menu_No, Menu_Name, Form_Name, Menu_Index) VALUES
    (910201, 'BS_CARD_ACCOUNT',     N'账户信息设置',   '/card/account',      1),
    (910202, 'BS_CARD_ACCOUNTTYPE', N'账户类别设置',   '/card/account-type', 2),
    (910203, 'BS_CARD_OPEN',        N'开户与销户',     '/card/account-open', 3),
    (910204, 'BS_CARD_FREEZE',      N'账户冻结与解冻', '/card/freeze',       4),
    (910205, 'BS_CARD_CHANGE',      N'换卡与补卡',     '/card/card-change',  5),
    (910206, 'BS_CARD_LOSS',        N'卡挂失与解挂',   '/card/card-loss',    6),
    (910207, 'BS_CARD_IDIMPORT',    N'导入授权 ID 卡', '/card/card-import',  7),
    (910208, 'BS_CARD_PERSONAL',    N'个人账户',       '/card/personal',     8);
INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
SELECT p.Menu_ID, 'BS', p.Menu_No, p.Menu_Name, 9001, 1, p.Form_Name, p.Menu_Index
  FROM @CardAcctPages p
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo m WHERE m.Menu_ID = p.Menu_ID);
GO
/*---------- 15.4 权限位与权限码映射 ----------*/
DECLARE @CardAcctRights TABLE (
    Menu_ID INT NOT NULL,
    Right_ID CHAR(1) NOT NULL,
    Right_Name NVARCHAR(20) NOT NULL,
    Permission_Code VARCHAR(64) NOT NULL,
    Sort_No TINYINT NOT NULL
);
INSERT INTO @CardAcctRights (Menu_ID, Right_ID, Right_Name, Permission_Code, Sort_No) VALUES
    (910201, '0', N'查看',     'card:account:view',          1),
    (910201, '1', N'保存',     'card:account:update',        2),
    (910202, '0', N'查看',     'card:accountType:view',      1),
    (910202, '1', N'新增',     'card:accountType:create',    2),
    (910202, '2', N'修改',     'card:accountType:update',    3),
    (910202, '3', N'停用',     'card:accountType:delete',    4),
    (910203, '0', N'查看',     'card:accountOpen:view',      1),
    (910203, '1', N'开户',     'card:accountOpen:open',      2),
    (910203, '2', N'修改卡',   'card:accountOpen:update',    3),
    (910203, '3', N'销户',     'card:accountOpen:close',     4),
    (910203, '4', N'销户复核', 'card:accountOpen:closeConfirm', 5),
    (910204, '0', N'查看',     'card:freeze:view',           1),
    (910204, '1', N'冻结',     'card:freeze:freeze',         2),
    (910204, '2', N'解冻',     'card:freeze:unfreeze',       3),
    (910205, '0', N'查看',     'card:cardChange:view',       1),
    (910205, '1', N'换卡补卡', 'card:cardChange:change',     2),
    (910206, '0', N'查看',     'card:cardLoss:view',         1),
    (910206, '1', N'挂失',     'card:cardLoss:loss',         2),
    (910206, '2', N'解挂',     'card:cardLoss:unloss',       3),
    (910207, '0', N'查看',     'card:cardImport:view',       1),
    (910207, '1', N'导入',     'card:cardImport:import',     2),
    (910207, '2', N'删除',     'card:cardImport:delete',     3),
    (910208, '0', N'查看',     'card:personal:view',         1),
    (910208, '1', N'改密',     'card:personal:changePwd',    2),
    (910208, '2', N'导出',     'card:personal:export',       3);
DECLARE @AcctMenuId INT, @AcctMenuNo VARCHAR(20);
DECLARE @AcctRightId CHAR(1), @AcctRightName NVARCHAR(20), @AcctCode VARCHAR(64);
DECLARE acct_right_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT Menu_ID, Right_ID, Right_Name, Permission_Code FROM @CardAcctRights ORDER BY Menu_ID, Sort_No;
OPEN acct_right_cursor;
FETCH NEXT FROM acct_right_cursor INTO @AcctMenuId, @AcctRightId, @AcctRightName, @AcctCode;
WHILE @@FETCH_STATUS = 0
BEGIN
    SELECT @AcctMenuNo = Menu_No FROM dbo.ST_MenuInfo WHERE Menu_ID = @AcctMenuId;
    IF @AcctMenuNo IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightValue WHERE Right_ID = @AcctRightId AND Form_Name = @AcctMenuNo)
            INSERT INTO dbo.ST_RightValue (Right_ID, Form_Name, Right_Name)
            VALUES (@AcctRightId, @AcctMenuNo, @AcctRightName);
        IF NOT EXISTS (SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID = @AcctMenuId AND Right_ID = @AcctRightId)
            INSERT INTO dbo.BS_RightCodeMap (Menu_ID, Right_ID, Permission_Code, Api_Route, Remark)
            VALUES (@AcctMenuId, @AcctRightId, @AcctCode, NULL, N'BS卡务中心账户与卡权限码');
    END
    FETCH NEXT FROM acct_right_cursor INTO @AcctMenuId, @AcctRightId, @AcctRightName, @AcctCode;
END
CLOSE acct_right_cursor;
DEALLOCATE acct_right_cursor;
/* 汇总每个菜单的权限位字符串 */
UPDATE ri
   SET ri.Right_Values = x.Rights
  FROM dbo.ST_RightInfo ri
  JOIN (
        SELECT Menu_ID, STUFF((SELECT '' + r.Right_ID
                                 FROM @CardAcctRights r
                                WHERE r.Menu_ID = c.Menu_ID
                                ORDER BY r.Right_ID
                                FOR XML PATH('')), 1, 0, '') AS Rights
          FROM @CardAcctRights c
         GROUP BY c.Menu_ID
       ) x ON x.Menu_ID = ri.Menu_ID;
INSERT INTO dbo.ST_RightInfo (Menu_ID, Form_Name, Right_Values, Remark)
SELECT x.Menu_ID, m.Menu_No, x.Rights, N'BS卡务中心账户与卡权限位'
  FROM (
        SELECT Menu_ID, STUFF((SELECT '' + r.Right_ID
                                 FROM @CardAcctRights r
                                WHERE r.Menu_ID = c.Menu_ID
                                ORDER BY r.Right_ID
                                FOR XML PATH('')), 1, 0, '') AS Rights
          FROM @CardAcctRights c
         GROUP BY c.Menu_ID
       ) x
  JOIN dbo.ST_MenuInfo m ON m.Menu_ID = x.Menu_ID
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_RightInfo ri WHERE ri.Menu_ID = x.Menu_ID);
/* 管理员角色默认拥有全部账户与卡权限位 */
UPDATE rr
   SET rr.Right_Values = ri.Right_Values
  FROM dbo.ST_RoleRight rr
  JOIN dbo.ST_RightInfo ri ON ri.Menu_ID = rr.Menu_ID
 WHERE rr.Role_No = 'Administrators'
   AND ri.Menu_ID IN (910201, 910202, 910203, 910204, 910205, 910206, 910207, 910208)
   AND ISNULL(rr.Right_Values, '') <> ri.Right_Values;
INSERT INTO dbo.ST_RoleRight (Role_No, Menu_ID, Right_Values)
SELECT 'Administrators', ri.Menu_ID, ri.Right_Values
  FROM dbo.ST_RightInfo ri
 WHERE ri.Menu_ID IN (910201, 910202, 910203, 910204, 910205, 910206, 910207, 910208)
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_RoleRight rr WHERE rr.Role_No = 'Administrators' AND rr.Menu_ID = ri.Menu_ID);
GO
/*---------- 15.5 配置项 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Open.SupplyRemark')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Open.SupplyRemark', N'开户充值', N'开户时写入 ST_SupplyFund.Remark 的固定文案，与 CS 保持可配置一致');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Change.BlackRemark')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Change.BlackRemark', N'换卡产生', N'换卡后旧卡号写入 ST_BlackPerson 的备注');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Close.BlackRemark')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Close.BlackRemark', N'销卡产生', N'销户后卡号写入 ST_BlackPerson 的备注');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.PwdVerify.Mode')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.PwdVerify.Mode', 'Card', N'卡密码校验模式：Card 必须校验卡密码；Manager 仅需复核码；Both 二者其一');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Pwd.SyncCard')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Pwd.SyncCard', '1', N'改密是否必须写卡成功后才写库：1 必须、0 允许仅写库（标注卡内未同步）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Pwd.AllowView')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Pwd.AllowView', '0', N'是否允许查看卡密码明文：1 允许（需复核码并写审计）、0 关闭');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Pwd.MaxFail')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Pwd.MaxFail', '5', N'卡密码连续失败锁定阈值，达到后锁定 Card.Pwd.LockMinutes 分钟');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Pwd.LockMinutes')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Pwd.LockMinutes', '10', N'卡密码失败锁定时长（分钟），仅影响 BS 操作');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Loss.RemindDays')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Loss.RemindDays', '30', N'挂失超过该天数进入长期挂失清单');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Loss.AutoCloseDays')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Loss.AutoCloseDays', '0', N'超期挂失转入建议销户清单的天数，0 表示不处理');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Close.CheckInflight')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Close.CheckInflight', '1', N'销户是否校验在途交易：1 校验、0 关闭');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Open.CheckBlacklist')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Open.CheckBlacklist', '1', N'开户是否校验卡号黑名单：1 命中时提示二次确认、0 不校验');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'SuperPwd.Enabled')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('SuperPwd.Enabled', '1', N'是否启用 CS 超级密码（ST_ONECARD 或 Admin 密码）校验');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Freeze.BatchLimit')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Freeze.BatchLimit', '200', N'批量冻结单次上限（条）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.IdCard.BatchDeleteLimit')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.IdCard.BatchDeleteLimit', '100', N'授权 ID 卡批量删除单次上限（条）');
GO
/*==============================================================================
  第 16 节  卡务中心 - 资金业务
  依据《人脸通BS系统-卡务中心-资金业务详细设计文档》
  - 只增不删：不修改、不重命名、不删除 CS 既有对象
  - 资金权威数据仍写 ST_SupplyFund / ST_TakeFund / ST_TransferAccount /
    ST_Subsidy / ST_SubsidyAccount / XF_Subsidy / XF_PayRecord 等 CS 表
  - 本模块只新增 BS_FundLog（资金动作审计）、BS_SubsidyBatch（补贴批次）、
    BS_SubsidyBatchItem（批次逐人明细）、BS_PayOrderNote（人工对账标记）四张表
  - 脚本幂等，可重复执行
==============================================================================*/
/*---------- 16.1 新增表 ----------*/
IF OBJECT_ID('dbo.BS_FundLog', 'U') IS NULL
    CREATE TABLE dbo.BS_FundLog (
        ID_KEY          BIGINT IDENTITY(1,1) NOT NULL,
        Person_ID       INT           NOT NULL,
        Card_No         VARCHAR(12)   NULL,
        Op_Type         VARCHAR(20)   NOT NULL,
        Amount          MONEY         NULL,
        Before_Balance  MONEY         NULL,
        After_Balance   MONEY         NULL,
        Before_Small    MONEY         NULL,
        After_Small     MONEY         NULL,
        Before_Subsidy  MONEY         NULL,
        After_Subsidy   MONEY         NULL,
        Voucher_No      VARCHAR(30)   NULL,
        Request_No      VARCHAR(40)   NULL,
        Source          VARCHAR(20)   NULL,
        Op_User         VARCHAR(20)   NOT NULL,
        Op_Time         DATETIME      NOT NULL CONSTRAINT DF_BS_FundLog_Time DEFAULT (GETDATE()),
        Client_IP       VARCHAR(50)   NULL,
        Remark          VARCHAR(200)  NULL,
        Ext1            VARCHAR(100)  NULL,
        Ext2            VARCHAR(100)  NULL,
        CONSTRAINT PK_BS_FundLog PRIMARY KEY CLUSTERED (ID_KEY ASC)
    );
GO
IF OBJECT_ID('dbo.BS_SubsidyBatch', 'U') IS NULL
    CREATE TABLE dbo.BS_SubsidyBatch (
        Batch_No      VARCHAR(20)   NOT NULL,
        Subsidy_Date  DATETIME      NOT NULL,
        Amount        MONEY         NOT NULL CONSTRAINT DF_BS_SubsidyBatch_Amount DEFAULT (0),
        Data_Type     INT           NOT NULL CONSTRAINT DF_BS_SubsidyBatch_Type DEFAULT (0),
        Scope_Desc    VARCHAR(200)  NULL,
        Person_Count  INT           NOT NULL CONSTRAINT DF_BS_SubsidyBatch_Person DEFAULT (0),
        Total_Amount  MONEY         NOT NULL CONSTRAINT DF_BS_SubsidyBatch_Total DEFAULT (0),
        Success_Count INT           NOT NULL CONSTRAINT DF_BS_SubsidyBatch_Success DEFAULT (0),
        Fail_Count    INT           NOT NULL CONSTRAINT DF_BS_SubsidyBatch_Fail DEFAULT (0),
        Status        VARCHAR(10)   NOT NULL CONSTRAINT DF_BS_SubsidyBatch_Status DEFAULT ('DRAFT'),
        Remark        VARCHAR(200)  NULL,
        Create_User   VARCHAR(20)   NOT NULL,
        Create_Time   DATETIME      NOT NULL CONSTRAINT DF_BS_SubsidyBatch_Create DEFAULT (GETDATE()),
        Finish_Time   DATETIME      NULL,
        CONSTRAINT PK_BS_SubsidyBatch PRIMARY KEY CLUSTERED (Batch_No ASC)
    );
GO
IF OBJECT_ID('dbo.BS_SubsidyBatchItem', 'U') IS NULL
    CREATE TABLE dbo.BS_SubsidyBatchItem (
        Batch_No      VARCHAR(20)   NOT NULL,
        Person_ID     INT           NOT NULL,
        Card_No       VARCHAR(12)   NULL,
        Amount        MONEY         NOT NULL CONSTRAINT DF_BS_SubsidyBatchItem_Amount DEFAULT (0),
        Status        VARCHAR(10)   NOT NULL CONSTRAINT DF_BS_SubsidyBatchItem_Status DEFAULT ('PENDING'),
        Error_Message VARCHAR(200)  NULL,
        Op_Time       DATETIME      NULL,
        CONSTRAINT PK_BS_SubsidyBatchItem PRIMARY KEY CLUSTERED (Batch_No ASC, Person_ID ASC)
    );
GO
IF OBJECT_ID('dbo.BS_PayOrderNote', 'U') IS NULL
    CREATE TABLE dbo.BS_PayOrderNote (
        ID_KEY             BIGINT IDENTITY(1,1) NOT NULL,
        OrderID            VARCHAR(30)  NOT NULL,
        Pay_State_Snapshot INT          NOT NULL CONSTRAINT DF_BS_PayOrderNote_State DEFAULT (0),
        Note_Type          VARCHAR(20)  NOT NULL,
        Note_Text          VARCHAR(200) NULL,
        Op_User            VARCHAR(20)  NOT NULL,
        Op_Time            DATETIME     NOT NULL CONSTRAINT DF_BS_PayOrderNote_Time DEFAULT (GETDATE()),
        Ext1               VARCHAR(100) NULL,
        CONSTRAINT PK_BS_PayOrderNote PRIMARY KEY CLUSTERED (ID_KEY ASC)
    );
GO
/*---------- 16.2 索引补充 ----------*/
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_FundLog_Person' AND object_id = OBJECT_ID('dbo.BS_FundLog'))
    CREATE INDEX IX_BS_FundLog_Person ON dbo.BS_FundLog (Person_ID ASC, Op_Time DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_FundLog_Type' AND object_id = OBJECT_ID('dbo.BS_FundLog'))
    CREATE INDEX IX_BS_FundLog_Type ON dbo.BS_FundLog (Op_Type ASC, Op_Time DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_FundLog_Request' AND object_id = OBJECT_ID('dbo.BS_FundLog'))
    CREATE UNIQUE INDEX IX_BS_FundLog_Request ON dbo.BS_FundLog (Request_No) WHERE Request_No IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_FundLog_Voucher' AND object_id = OBJECT_ID('dbo.BS_FundLog'))
    CREATE INDEX IX_BS_FundLog_Voucher ON dbo.BS_FundLog (Voucher_No);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_SubsidyBatch_Date' AND object_id = OBJECT_ID('dbo.BS_SubsidyBatch'))
    CREATE INDEX IX_BS_SubsidyBatch_Date ON dbo.BS_SubsidyBatch (Subsidy_Date DESC, Status);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_SubsidyBatchItem_Person' AND object_id = OBJECT_ID('dbo.BS_SubsidyBatchItem'))
    CREATE INDEX IX_BS_SubsidyBatchItem_Person ON dbo.BS_SubsidyBatchItem (Person_ID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_PayOrderNote_Order' AND object_id = OBJECT_ID('dbo.BS_PayOrderNote'))
    CREATE INDEX IX_BS_PayOrderNote_Order ON dbo.BS_PayOrderNote (OrderID ASC, Op_Time DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_SupplyFund_Date' AND object_id = OBJECT_ID('dbo.ST_SupplyFund'))
    CREATE INDEX IX_ST_SupplyFund_Date ON dbo.ST_SupplyFund (Supply_Date DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_TakeFund_Person_Date' AND object_id = OBJECT_ID('dbo.ST_TakeFund'))
    CREATE INDEX IX_ST_TakeFund_Person_Date ON dbo.ST_TakeFund (Person_ID ASC, Take_Date DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_TransferAccount_Person_Date' AND object_id = OBJECT_ID('dbo.ST_TransferAccount'))
    CREATE INDEX IX_ST_TransferAccount_Person_Date ON dbo.ST_TransferAccount (Person_ID ASC, Transfer_Date DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_Subsidy_Person_Date' AND object_id = OBJECT_ID('dbo.ST_Subsidy'))
    CREATE INDEX IX_ST_Subsidy_Person_Date ON dbo.ST_Subsidy (Person_ID ASC, Subsidy_Date DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_XF_PayRecord_State' AND object_id = OBJECT_ID('dbo.XF_PayRecord'))
    CREATE INDEX IX_XF_PayRecord_State ON dbo.XF_PayRecord (Pay_state ASC, Consume_Time DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_XF_PayRecord_Order' AND object_id = OBJECT_ID('dbo.XF_PayRecord'))
    CREATE INDEX IX_XF_PayRecord_Order ON dbo.XF_PayRecord (OrderID ASC);
GO
/*---------- 16.3 卡务中心-资金业务 菜单 ----------*/
DECLARE @CardFundPages TABLE (
    Menu_ID INT NOT NULL,
    Menu_No VARCHAR(20) NOT NULL,
    Menu_Name NVARCHAR(20) NOT NULL,
    Form_Name VARCHAR(50) NOT NULL,
    Menu_Index TINYINT NOT NULL
);
INSERT INTO @CardFundPages (Menu_ID, Menu_No, Menu_Name, Form_Name, Menu_Index) VALUES
    (910301, 'BS_CARD_RECHARGE', N'充值存款',       '/card/recharge',     1),
    (910302, 'BS_CARD_WITHDRAW', N'用户取款',       '/card/withdraw',     2),
    (910303, 'BS_CARD_TRANSFER', N'小金额转账',     '/card/transfer',     3),
    (910304, 'BS_CARD_SUBSIDY',  N'补贴发放',       '/card/subsidy',      4),
    (910305, 'BS_CARD_CASHIER',  N'出纳授权',       '/card/cashier-auth', 5),
    (910306, 'BS_CARD_PAYORDER', N'支付订单与日志', '/card/pay-order',    6);
INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
SELECT p.Menu_ID, 'BS', p.Menu_No, p.Menu_Name, 9001, 1, p.Form_Name, p.Menu_Index
  FROM @CardFundPages p
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo m WHERE m.Menu_ID = p.Menu_ID);
GO
/*---------- 16.4 权限位与权限码映射 ----------*/
DECLARE @CardFundRights TABLE (
    Menu_ID INT NOT NULL,
    Right_ID CHAR(1) NOT NULL,
    Right_Name NVARCHAR(20) NOT NULL,
    Permission_Code VARCHAR(64) NOT NULL,
    Sort_No TINYINT NOT NULL
);
INSERT INTO @CardFundRights (Menu_ID, Right_ID, Right_Name, Permission_Code, Sort_No) VALUES
    (910301, '0', N'查看',     'card:recharge:view',      1),
    (910301, '1', N'充值',     'card:recharge:deposit',   2),
    (910302, '0', N'查看',     'card:withdraw:view',      1),
    (910302, '1', N'取款',     'card:withdraw:withdraw',  2),
    (910303, '0', N'查看',     'card:transfer:view',      1),
    (910303, '1', N'转账',     'card:transfer:transfer',  2),
    (910304, '0', N'查看',     'card:subsidy:view',       1),
    (910304, '1', N'发放',     'card:subsidy:issue',      2),
    (910304, '2', N'领取撤销', 'card:subsidy:collect',    3),
    (910304, '3', N'补贴清理', 'card:subsidy:clear',      4),
    (910305, '0', N'查看',     'card:cashierAuth:view',   1),
    (910305, '1', N'授权',     'card:cashierAuth:assign', 2),
    (910306, '0', N'查看',     'card:payOrder:view',      1),
    (910306, '1', N'导出',     'card:payOrder:export',    2),
    (910306, '2', N'对账标记', 'card:payOrder:note',      3);
DECLARE @FundMenuId INT, @FundMenuNo VARCHAR(20);
DECLARE @FundRightId CHAR(1), @FundRightName NVARCHAR(20), @FundCode VARCHAR(64);
DECLARE fund_right_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT Menu_ID, Right_ID, Right_Name, Permission_Code FROM @CardFundRights ORDER BY Menu_ID, Sort_No;
OPEN fund_right_cursor;
FETCH NEXT FROM fund_right_cursor INTO @FundMenuId, @FundRightId, @FundRightName, @FundCode;
WHILE @@FETCH_STATUS = 0
BEGIN
    SELECT @FundMenuNo = Menu_No FROM dbo.ST_MenuInfo WHERE Menu_ID = @FundMenuId;
    IF @FundMenuNo IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightValue WHERE Right_ID = @FundRightId AND Form_Name = @FundMenuNo)
            INSERT INTO dbo.ST_RightValue (Right_ID, Form_Name, Right_Name)
            VALUES (@FundRightId, @FundMenuNo, @FundRightName);
        IF NOT EXISTS (SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID = @FundMenuId AND Right_ID = @FundRightId)
            INSERT INTO dbo.BS_RightCodeMap (Menu_ID, Right_ID, Permission_Code, Api_Route, Remark)
            VALUES (@FundMenuId, @FundRightId, @FundCode, NULL, N'BS卡务中心资金业务权限码');
    END
    FETCH NEXT FROM fund_right_cursor INTO @FundMenuId, @FundRightId, @FundRightName, @FundCode;
END
CLOSE fund_right_cursor;
DEALLOCATE fund_right_cursor;
/* 汇总每个菜单的权限位字符串 */
UPDATE ri
   SET ri.Right_Values = x.Rights
  FROM dbo.ST_RightInfo ri
  JOIN (
        SELECT Menu_ID, STUFF((SELECT '' + r.Right_ID
                                 FROM @CardFundRights r
                                WHERE r.Menu_ID = c.Menu_ID
                                ORDER BY r.Right_ID
                                FOR XML PATH('')), 1, 0, '') AS Rights
          FROM @CardFundRights c
         GROUP BY c.Menu_ID
       ) x ON x.Menu_ID = ri.Menu_ID;
INSERT INTO dbo.ST_RightInfo (Menu_ID, Form_Name, Right_Values, Remark)
SELECT x.Menu_ID, m.Menu_No, x.Rights, N'BS卡务中心资金业务权限位'
  FROM (
        SELECT Menu_ID, STUFF((SELECT '' + r.Right_ID
                                 FROM @CardFundRights r
                                WHERE r.Menu_ID = c.Menu_ID
                                ORDER BY r.Right_ID
                                FOR XML PATH('')), 1, 0, '') AS Rights
          FROM @CardFundRights c
         GROUP BY c.Menu_ID
       ) x
  JOIN dbo.ST_MenuInfo m ON m.Menu_ID = x.Menu_ID
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_RightInfo ri WHERE ri.Menu_ID = x.Menu_ID);
/* 管理员角色默认拥有全部资金业务权限位 */
UPDATE rr
   SET rr.Right_Values = ri.Right_Values
  FROM dbo.ST_RoleRight rr
  JOIN dbo.ST_RightInfo ri ON ri.Menu_ID = rr.Menu_ID
 WHERE rr.Role_No = 'Administrators'
   AND ri.Menu_ID IN (910301, 910302, 910303, 910304, 910305, 910306)
   AND ISNULL(rr.Right_Values, '') <> ri.Right_Values;
INSERT INTO dbo.ST_RoleRight (Role_No, Menu_ID, Right_Values)
SELECT 'Administrators', ri.Menu_ID, ri.Right_Values
  FROM dbo.ST_RightInfo ri
 WHERE ri.Menu_ID IN (910301, 910302, 910303, 910304, 910305, 910306)
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_RoleRight rr WHERE rr.Role_No = 'Administrators' AND rr.Menu_ID = ri.Menu_ID);
GO
/* 出纳授权沿用既有的 system:cashierAuth 接口，卡务中心使用 card 域权限码，
   后端在两个权限码上任一命中即放行，此处补一条映射说明便于运维核对 */
IF NOT EXISTS (SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID = 910305 AND Right_ID = '1')
    INSERT INTO dbo.BS_RightCodeMap (Menu_ID, Right_ID, Permission_Code, Api_Route, Remark)
    VALUES (910305, '1', 'card:cashierAuth:assign', 'PUT /api/system/cashier-auths/{userNo}', N'兼容 system:cashierAuth:assign');
GO
/*---------- 16.5 配置项 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Fund.MaxAmount')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Fund.MaxAmount', '50000', N'资金业务单笔上限（元）：充值、取款、转账共用，0 表示不限制');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Fund.ShowTakeAll')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Fund.ShowTakeAll', '0', N'取款页是否显示「取全部」：1 显示、0 隐藏；CS 同名参数为 IsShowTakeAll');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Fund.RechargeRemark')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Fund.RechargeRemark', N'窗口充值', N'充值流水 ST_SupplyFund.Remark 的默认文案');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Fund.WithdrawRemark')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Fund.WithdrawRemark', N'窗口取款', N'取款流水 ST_TakeFund.Remark 的默认文案');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Fund.TransferRemark')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Fund.TransferRemark', N'窗口转账', N'转账流水 ST_TransferAccount.Remark 的默认文案');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Transfer.CheckSmallMax')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Transfer.CheckSmallMax', '1', N'小金额转账是否校验小账户上限：1 校验（BS 默认，CS 不校验）、0 关闭');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Fund.RequireCardWritten')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Fund.RequireCardWritten', '1', N'IC 卡资金动作是否必须回传写卡成功标识：1 必须、0 允许未读卡直接记账');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Fund.PwdMaxFail')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Fund.PwdMaxFail', '5', N'资金业务卡密码连续失败锁定阈值，达到后锁定 Card.Fund.PwdLockMinutes 分钟');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Fund.PwdLockMinutes')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Fund.PwdLockMinutes', '10', N'资金业务卡密码失败锁定时长（分钟），仅影响 BS 操作');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Subsidy.BatchSize')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Subsidy.BatchSize', '500', N'补贴发放单批人数，超过时拆批提交');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Subsidy.MaxPersons')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Subsidy.MaxPersons', '500', N'单个补贴批次人数上限，超过时要求缩小范围');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Subsidy.ClearConfirm')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Subsidy.ClearConfirm', N'确认清理', N'补贴清理需输入的确认短语');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.PayOrder.ExportLimit')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.PayOrder.ExportLimit', '5000', N'支付订单单次导出上限（条）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.PayOrder.RangeDays')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.PayOrder.RangeDays', '31', N'支付订单查询允许的最长时间跨度（天）');
GO
/*---------- 16.6 数据字典登记（可选，对象不存在时跳过） ----------*/
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BS_FundLog')
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Is_SysCol, Remark)
    VALUES ('BS_FundLog', N'资金动作审计', 1, N'BS 卡务中心资金业务');
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BS_SubsidyBatch')
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Is_SysCol, Remark)
    VALUES ('BS_SubsidyBatch', N'补贴发放批次', 1, N'BS 卡务中心资金业务');
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BS_SubsidyBatchItem')
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Is_SysCol, Remark)
    VALUES ('BS_SubsidyBatchItem', N'补贴批次逐人明细', 1, N'BS 卡务中心资金业务');
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BS_PayOrderNote')
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Is_SysCol, Remark)
    VALUES ('BS_PayOrderNote', N'支付订单人工对账标记', 1, N'BS 卡务中心资金业务');
GO

/*==============================================================================
  第 17 节  卡务中心 - 读写卡（USB HID 读卡器）
  依据《人脸通BS系统-卡务中心-账户与卡详细设计文档》与 CS 的 MFRC500 读写卡实现
  - 只增不删：不修改、不重命名、不删除 CS 既有对象
  - 读卡器操作全部在浏览器端通过 WebHID 完成，服务端只下发参数、校验卡号、留审计
  - 新增 BS_CardReaderOp（写卡审计）一张表；参数统一放 BS_SysConfig
  - 脚本幂等，可重复执行
==============================================================================*/
/*---------- 17.1 新增表：写卡审计 ----------*/
IF OBJECT_ID('dbo.BS_CardReaderOp', 'U') IS NULL
    CREATE TABLE dbo.BS_CardReaderOp (
        ID_KEY          BIGINT IDENTITY(1,1) NOT NULL,
        Scene           VARCHAR(20)   NOT NULL,   -- ISSUE/CHANGE/RECHARGE/WITHDRAW/TRANSFER/PASSWORD/DCORDER/BIND
        Card_No         VARCHAR(12)   NULL,
        Person_ID       INT           NULL,
        Card_SN         VARCHAR(20)   NULL,       -- 卡序列号（IC 卡 UID / ID 卡序列号）
        Success         BIT           NOT NULL CONSTRAINT DF_BS_CardReaderOp_Succ DEFAULT (0),
        Step_Count      INT           NOT NULL CONSTRAINT DF_BS_CardReaderOp_Step DEFAULT (0),
        Steps           NVARCHAR(MAX) NULL,       -- 逐步结果 JSON
        Card_Snapshot   NVARCHAR(MAX) NULL,       -- 写后卡内数据快照 JSON
        Request_No      VARCHAR(40)   NULL,
        Client_Time     DATETIME      NULL,       -- 浏览器侧写卡完成时间
        Op_User         VARCHAR(20)   NOT NULL,
        Op_Time         DATETIME      NOT NULL CONSTRAINT DF_BS_CardReaderOp_Time DEFAULT (GETDATE()),
        Client_IP       VARCHAR(50)   NULL,
        Remark          VARCHAR(200)  NULL,
        CONSTRAINT PK_BS_CardReaderOp PRIMARY KEY CLUSTERED (ID_KEY ASC)
    );
GO
IF OBJECT_ID('dbo.BS_CardReaderOp', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_CardReaderOp_Card' AND object_id = OBJECT_ID('dbo.BS_CardReaderOp'))
    CREATE INDEX IX_BS_CardReaderOp_Card ON dbo.BS_CardReaderOp (Card_No, Op_Time DESC);
GO
IF OBJECT_ID('dbo.BS_CardReaderOp', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_CardReaderOp_User' AND object_id = OBJECT_ID('dbo.BS_CardReaderOp'))
    CREATE INDEX IX_BS_CardReaderOp_User ON dbo.BS_CardReaderOp (Op_User, Op_Time DESC);
GO

/*---------- 17.2 读卡器参数（BS_SysConfig） ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Reader.Enabled')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Reader.Enabled', '1', N'读卡器总开关：1 开启、0 关闭（关闭后前端不显示读卡入口）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Reader.VendorId')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Reader.VendorId', '1155', N'读卡器 USB VID，十进制；1155 = 0x0483');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Reader.ProductId')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Reader.ProductId', '22416', N'读卡器 USB PID，十进制；22416 = 0x5790');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Reader.CompCode')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Reader.CompCode', '0', N'写入卡内的公司代码（12 扇区 0 块 9~12 字节），0 表示不校验不写入');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Reader.WritePersonName')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Reader.WritePersonName', '1', N'发卡时是否把姓名写入 13 扇区 0 块（对应 CS 的 gIsWritePersonName）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Reader.UseSmallAccount')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Reader.UseSmallAccount', '1', N'是否启用小账户扇区（11/14），0 对应 CS 的 gIsNoUseSmall');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Reader.RequireChecksum')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Reader.RequireChecksum', '1', N'读卡时是否要求 12 扇区 0 块校验反自洽：1 要求（挡住非本系统卡）、0 不要求');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Reader.AckTimeoutMs')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Reader.AckTimeoutMs', '1500', N'单条读卡器命令等待应答超时（毫秒）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Card.Reader.CardTimeoutMs')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Card.Reader.CardTimeoutMs', '4000', N'寻卡总超时（毫秒），对应 CS 的 20 次 × 200ms 轮询');
GO

/*---------- 17.3 数据字典登记（可选，对象不存在时跳过） ----------*/
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BS_CardReaderOp')
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Is_SysCol, Remark)
    VALUES ('BS_CardReaderOp', N'读写卡审计', 1, N'BS 卡务中心前端 WebHID 写卡记录');
GO
/*==============================================================================
  第 18 节  卡务中心 - 结算与报表
  依据《人脸通BS系统-卡务中心-结算与报表详细设计文档》
  - 只增不删：不修改、不重命名、不删除 CS 既有对象
  - 报表数据全部实时取自 CS 既有表与既有存储过程：
      st_pd_AccountRep / st_pd_CardForegiftCharge / st_pd_CardStatusRep /
      st_fn_PersonTransStat；本模块不复制任何资金事实数据
  - 本模块只新增 BS_ReportJob（异步导出任务）、BS_ReportSnapshot（月结快照）两张表
  - 月结快照为可选的性能优化：表为空时后端自动回退到 st_fn_PersonTransStat 推算
  - 脚本幂等，可重复执行
==============================================================================*/
/*---------- 18.0 旧版同名表结构对齐（必须排在 18.1 之前） ----------
   早期版本曾用另一套字段建过同名表：
     BS_ReportJob      ：Job_ID / Report_Code / Params_Json / Progress / Message
     BS_ReportSnapshot ：Snapshot_ID / Dept_No / Small_Balance / Subsidy_Balance
   这类表已存在时，18.1 / 18.2 的 IF OBJECT_ID(...) IS NULL 会整段跳过建表，
   随后 18.3 建索引立即报「列名 'Expire_Time' 无效」，后端读写也全部对不上字段。
   处理原则：空表按新结构重建；已有数据的旧表一律不删，报错交由人工迁移。
--------------------------------------------------------------- */
IF OBJECT_ID('dbo.BS_ReportJob', 'U') IS NOT NULL
   AND COL_LENGTH('dbo.BS_ReportJob', 'Job_No') IS NULL
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.BS_ReportJob)
    BEGIN
        RAISERROR(N'BS_ReportJob 为旧版结构且已有数据，请先人工迁移数据再执行本脚本。', 16, 1);
        RETURN;
    END
    DROP TABLE dbo.BS_ReportJob;   -- 旧版空表：结构不符，整表重建
END
IF OBJECT_ID('dbo.BS_ReportSnapshot', 'U') IS NOT NULL
   AND COL_LENGTH('dbo.BS_ReportSnapshot', 'Snapshot_Date') IS NULL
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.BS_ReportSnapshot)
    BEGIN
        RAISERROR(N'BS_ReportSnapshot 为旧版结构且已有数据，请先人工迁移数据再执行本脚本。', 16, 1);
        RETURN;
    END
    DROP TABLE dbo.BS_ReportSnapshot;   -- 旧版空表：结构不符，整表重建
END
GO
/*---------- 18.1 新增表：异步导出任务 ----------*/
IF OBJECT_ID('dbo.BS_ReportJob', 'U') IS NULL
    CREATE TABLE dbo.BS_ReportJob (
        Job_No          VARCHAR(20)   NOT NULL,   -- RPT + yyyyMMddHHmmss + 3 位序号
        Report_Key      VARCHAR(40)   NOT NULL,   -- card.report.cashier / balance / cardState / fundDetail / roster
        Report_Name     NVARCHAR(40)  NULL,
        View_Mode       VARCHAR(20)   NULL,       -- 报表内部视图：summary / detail / opendate / stock
        Param_Json      NVARCHAR(MAX) NULL,       -- 查询条件快照，执行时反序列化重放
        Status          TINYINT       NOT NULL CONSTRAINT DF_BS_ReportJob_Status DEFAULT (0), -- 0 排队 1 生成中 2 成功 3 失败 4 取消
        Row_Count       INT           NOT NULL CONSTRAINT DF_BS_ReportJob_Rows   DEFAULT (0),
        File_Name       NVARCHAR(200) NULL,
        File_Path       NVARCHAR(400) NULL,
        File_Size       BIGINT        NULL,
        Error_Msg       NVARCHAR(400) NULL,
        Create_User     VARCHAR(20)   NOT NULL,
        Create_Time     DATETIME      NOT NULL CONSTRAINT DF_BS_ReportJob_Create DEFAULT (GETDATE()),
        Start_Time      DATETIME      NULL,
        Finish_Time     DATETIME      NULL,
        Expire_Time     DATETIME      NULL,       -- 过期后文件由清理任务删除（Report.Export.KeepDays）
        Client_IP       VARCHAR(50)   NULL,
        CONSTRAINT PK_BS_ReportJob PRIMARY KEY CLUSTERED (Job_No ASC)
    );
GO
/*---------- 18.2 新增表：月结快照（账户余额表历史月份口径） ----------*/
IF OBJECT_ID('dbo.BS_ReportSnapshot', 'U') IS NULL
    CREATE TABLE dbo.BS_ReportSnapshot (
        Period              VARCHAR(6)    NOT NULL,   -- yyyyMM
        Snapshot_Date       DATE          NOT NULL,   -- 快照对应的月末日
        Report_Key          VARCHAR(40)   NOT NULL CONSTRAINT DF_BS_ReportSnapshot_Key DEFAULT ('card.report.balance'),
        Dept_ID             INT           NULL,
        Dept_No             VARCHAR(20)   NOT NULL,
        Dept_Name           NVARCHAR(60)  NULL,
        Person_Count        INT           NOT NULL CONSTRAINT DF_BS_ReportSnapshot_Psn DEFAULT (0),
        Card_Count          INT           NOT NULL CONSTRAINT DF_BS_ReportSnapshot_Card DEFAULT (0),
        Card_Balance        MONEY         NOT NULL CONSTRAINT DF_BS_ReportSnapshot_Bal DEFAULT (0),
        Card_SmallBalance   MONEY         NOT NULL CONSTRAINT DF_BS_ReportSnapshot_Small DEFAULT (0),
        Subsidy_Fund        MONEY         NOT NULL CONSTRAINT DF_BS_ReportSnapshot_Sub DEFAULT (0),
        Create_Time         DATETIME      NOT NULL CONSTRAINT DF_BS_ReportSnapshot_Create DEFAULT (GETDATE()),
        CONSTRAINT PK_BS_ReportSnapshot PRIMARY KEY CLUSTERED (Period ASC, Snapshot_Date ASC, Report_Key ASC, Dept_No ASC)
    );
GO
/*---------- 18.3 索引补充 ----------*/
IF OBJECT_ID('dbo.BS_ReportJob', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ReportJob_Status' AND object_id = OBJECT_ID('dbo.BS_ReportJob'))
    CREATE INDEX IX_BS_ReportJob_Status ON dbo.BS_ReportJob (Status ASC, Create_Time ASC);
IF OBJECT_ID('dbo.BS_ReportJob', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ReportJob_User' AND object_id = OBJECT_ID('dbo.BS_ReportJob'))
    CREATE INDEX IX_BS_ReportJob_User ON dbo.BS_ReportJob (Create_User ASC, Create_Time DESC);
IF OBJECT_ID('dbo.BS_ReportJob', 'U') IS NOT NULL
   AND COL_LENGTH('dbo.BS_ReportJob', 'Expire_Time') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ReportJob_Expire' AND object_id = OBJECT_ID('dbo.BS_ReportJob'))
    CREATE INDEX IX_BS_ReportJob_Expire ON dbo.BS_ReportJob (Expire_Time ASC) WHERE Expire_Time IS NOT NULL;
IF OBJECT_ID('dbo.BS_ReportSnapshot', 'U') IS NOT NULL
   AND COL_LENGTH('dbo.BS_ReportSnapshot', 'Snapshot_Date') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ReportSnapshot_Period' AND object_id = OBJECT_ID('dbo.BS_ReportSnapshot'))
    CREATE INDEX IX_BS_ReportSnapshot_Period ON dbo.BS_ReportSnapshot (Period ASC, Snapshot_Date ASC, Report_Key ASC);
GO
/* 报表读取侧的索引：均为只增，不改变 CS 的读写语义与执行计划代价 */
IF OBJECT_ID('dbo.XF_Consume', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_XF_Consume_Time' AND object_id = OBJECT_ID('dbo.XF_Consume'))
    CREATE INDEX IX_XF_Consume_Time ON dbo.XF_Consume (Consume_Time ASC, Person_ID ASC) INCLUDE (Consume_Fund, Before_Fund);
IF OBJECT_ID('dbo.ST_SupplyFund', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_SupplyFund_Date' AND object_id = OBJECT_ID('dbo.ST_SupplyFund'))
    CREATE INDEX IX_ST_SupplyFund_Date ON dbo.ST_SupplyFund (Supply_Date ASC, Person_ID ASC) INCLUDE (Supply_Fund, Card_Balance);
IF OBJECT_ID('dbo.ST_TakeFund', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_TakeFund_Date' AND object_id = OBJECT_ID('dbo.ST_TakeFund'))
    CREATE INDEX IX_ST_TakeFund_Date ON dbo.ST_TakeFund (Take_Date ASC, Person_ID ASC) INCLUDE (Take_Fund, Card_Balance);
IF OBJECT_ID('dbo.ST_Subsidy', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_Subsidy_Date' AND object_id = OBJECT_ID('dbo.ST_Subsidy'))
    CREATE INDEX IX_ST_Subsidy_Date ON dbo.ST_Subsidy (Subsidy_Date ASC, Person_ID ASC) INCLUDE (Subsidy_Fund);
IF OBJECT_ID('dbo.ST_TransferAccount', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_TransferAccount_Date' AND object_id = OBJECT_ID('dbo.ST_TransferAccount'))
    CREATE INDEX IX_ST_TransferAccount_Date ON dbo.ST_TransferAccount (Transfer_Date ASC, Person_ID ASC) INCLUDE (Transfer_Fund, Card_Balance);
IF OBJECT_ID('dbo.ST_DeleteCard', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_DeleteCard_Date' AND object_id = OBJECT_ID('dbo.ST_DeleteCard'))
    CREATE INDEX IX_ST_DeleteCard_Date ON dbo.ST_DeleteCard (Del_Date ASC, Person_ID ASC) INCLUDE (Back_Fund, Back_SmallFund);
IF OBJECT_ID('dbo.ST_AlterCard', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ST_AlterCard_Date' AND object_id = OBJECT_ID('dbo.ST_AlterCard'))
    CREATE INDEX IX_ST_AlterCard_Date ON dbo.ST_AlterCard (Alter_Date ASC, Person_ID ASC) INCLUDE (Alter_Fee);
GO
/*---------- 18.4 卡务中心-结算与报表 菜单 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 9001)
    INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
    VALUES (9001, 'BS', 'BS_CARD', N'卡务中心', 9000, 1, NULL, 10);
GO
DECLARE @CardReportPages TABLE (
    Menu_ID INT NOT NULL,
    Menu_No VARCHAR(20) NOT NULL,
    Menu_Name NVARCHAR(20) NOT NULL,
    Form_Name VARCHAR(50) NOT NULL,
    Menu_Index TINYINT NOT NULL
);
INSERT INTO @CardReportPages (Menu_ID, Menu_No, Menu_Name, Form_Name, Menu_Index) VALUES
    (910401, 'BS_CARD_REP_CASHIER', N'会计出纳报表',   '/card/report/cashier',     1),
    (910402, 'BS_CARD_REP_BALANCE', N'账户余额表',     '/card/report/balance',     2),
    (910403, 'BS_CARD_REP_STATE',   N'卡状态统计表',   '/card/report/card-state',  3),
    (910404, 'BS_CARD_REP_FUND',    N'资金明细报表',   '/card/report/fund-detail', 4),
    (910405, 'BS_CARD_REP_ROSTER',  N'人员花名册',     '/card/report/roster',      5);
/* 注意：ST_MenuInfo.Menu_No 为 VARCHAR(20)，菜单编号必须控制在 20 字符内，
   BS_CARD_REPORT_CASHIER 之类的长名会触发「将截断字符串或二进制数据」并整批回滚。 */
INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
SELECT p.Menu_ID, 'BS', p.Menu_No, p.Menu_Name, 9001, 1, p.Form_Name, p.Menu_Index
  FROM @CardReportPages p
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo m WHERE m.Menu_ID = p.Menu_ID);
GO
/*---------- 18.5 权限位与权限码映射 ----------*/
DECLARE @CardReportRights TABLE (
    Menu_ID INT NOT NULL,
    Right_ID CHAR(1) NOT NULL,
    Right_Name NVARCHAR(20) NOT NULL,
    Permission_Code VARCHAR(64) NOT NULL,
    Sort_No TINYINT NOT NULL
);
INSERT INTO @CardReportRights (Menu_ID, Right_ID, Right_Name, Permission_Code, Sort_No) VALUES
    (910401, '0', N'查看', 'card:report:cashier:view',    1),
    (910401, '1', N'导出', 'card:report:cashier:export',  2),
    (910402, '0', N'查看', 'card:report:balance:view',    1),
    (910402, '1', N'导出', 'card:report:balance:export',  2),
    (910403, '0', N'查看', 'card:report:cardState:view',  1),
    (910403, '1', N'导出', 'card:report:cardState:export', 2),
    (910404, '0', N'查看', 'card:report:fundDetail:view', 1),
    (910404, '1', N'导出', 'card:report:fundDetail:export', 2),
    (910405, '0', N'查看', 'card:report:roster:view',     1),
    (910405, '1', N'导出', 'card:report:roster:export',   2);
DECLARE @RptMenuId INT, @RptMenuNo VARCHAR(20);
DECLARE @RptRightId CHAR(1), @RptRightName NVARCHAR(20), @RptCode VARCHAR(64);
DECLARE rpt_right_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT Menu_ID, Right_ID, Right_Name, Permission_Code FROM @CardReportRights ORDER BY Menu_ID, Sort_No;
OPEN rpt_right_cursor;
FETCH NEXT FROM rpt_right_cursor INTO @RptMenuId, @RptRightId, @RptRightName, @RptCode;
WHILE @@FETCH_STATUS = 0
BEGIN
    SELECT @RptMenuNo = Menu_No FROM dbo.ST_MenuInfo WHERE Menu_ID = @RptMenuId;
    IF @RptMenuNo IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightValue WHERE Right_ID = @RptRightId AND Form_Name = @RptMenuNo)
            INSERT INTO dbo.ST_RightValue (Right_ID, Form_Name, Right_Name)
            VALUES (@RptRightId, @RptMenuNo, @RptRightName);
        IF NOT EXISTS (SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID = @RptMenuId AND Right_ID = @RptRightId)
            INSERT INTO dbo.BS_RightCodeMap (Menu_ID, Right_ID, Permission_Code, Api_Route, Remark)
            VALUES (@RptMenuId, @RptRightId, @RptCode, NULL, N'BS卡务中心结算与报表权限码');
    END
    FETCH NEXT FROM rpt_right_cursor INTO @RptMenuId, @RptRightId, @RptRightName, @RptCode;
END
CLOSE rpt_right_cursor;
DEALLOCATE rpt_right_cursor;
/* 汇总每个菜单的权限位字符串 */
UPDATE ri
   SET ri.Right_Values = x.Rights
  FROM dbo.ST_RightInfo ri
  JOIN (
        SELECT Menu_ID, STUFF((SELECT '' + r.Right_ID
                                 FROM @CardReportRights r
                                WHERE r.Menu_ID = c.Menu_ID
                                ORDER BY r.Right_ID
                                FOR XML PATH('')), 1, 0, '') AS Rights
          FROM @CardReportRights c
         GROUP BY c.Menu_ID
       ) x ON x.Menu_ID = ri.Menu_ID;
INSERT INTO dbo.ST_RightInfo (Menu_ID, Form_Name, Right_Values, Remark)
SELECT x.Menu_ID, m.Menu_No, x.Rights, N'BS卡务中心结算与报表权限位'
  FROM (
        SELECT Menu_ID, STUFF((SELECT '' + r.Right_ID
                                 FROM @CardReportRights r
                                WHERE r.Menu_ID = c.Menu_ID
                                ORDER BY r.Right_ID
                                FOR XML PATH('')), 1, 0, '') AS Rights
          FROM @CardReportRights c
         GROUP BY c.Menu_ID
       ) x
  JOIN dbo.ST_MenuInfo m ON m.Menu_ID = x.Menu_ID
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_RightInfo ri WHERE ri.Menu_ID = x.Menu_ID);
/* 管理员角色默认拥有全部结算与报表权限位 */
UPDATE rr
   SET rr.Right_Values = ri.Right_Values
  FROM dbo.ST_RoleRight rr
  JOIN dbo.ST_RightInfo ri ON ri.Menu_ID = rr.Menu_ID
 WHERE rr.Role_No = 'Administrators'
   AND ri.Menu_ID IN (910401, 910402, 910403, 910404, 910405)
   AND ISNULL(rr.Right_Values, '') <> ri.Right_Values;
INSERT INTO dbo.ST_RoleRight (Role_No, Menu_ID, Right_Values)
SELECT 'Administrators', ri.Menu_ID, ri.Right_Values
  FROM dbo.ST_RightInfo ri
 WHERE ri.Menu_ID IN (910401, 910402, 910403, 910404, 910405)
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_RoleRight rr WHERE rr.Role_No = 'Administrators' AND rr.Menu_ID = ri.Menu_ID);
GO
/*---------- 18.6 配置项 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Report.Export.SyncLimit')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Report.Export.SyncLimit', '2000', N'同步导出阈值（行）：不大于该行数直接回流 xlsx，超过则转异步任务');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Report.Export.MaxRows')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Report.Export.MaxRows', '200000', N'单次导出最大行数，超过直接拒绝并提示收窄条件');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Report.Export.KeepDays')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Report.Export.KeepDays', '7', N'异步导出文件保留天数，过期后由清理任务删除');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Report.Export.Path')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Report.Export.Path', '', N'异步导出文件根目录，留空则使用站点目录下的 ReportExport');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Report.FundDetail.HistoryFrom')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Report.FundDetail.HistoryFrom', '2015-01-01', N'资金明细报表最早可查日期，早于该日期需走历史库');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Report.FundDetail.ScanLimit')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Report.FundDetail.ScanLimit', '300000', N'资金明细单次扫描流水上限，超过提示收窄条件（40908）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Report.LossRate.Warn')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Report.LossRate.Warn', '5%', N'卡状态统计表挂失率告警阈值，支持 5% 或 0.05 两种写法');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Report.RangeDays')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Report.RangeDays', '366', N'报表查询允许的最长时间跨度（天），超过返回 40905');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Report.Snapshot.Enabled')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Report.Snapshot.Enabled', '0', N'是否启用月结快照：1 历史月份读 BS_ReportSnapshot，0 一律按流水推算');
GO
/*---------- 18.7 数据字典登记（可选，对象不存在时跳过） ----------*/
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BS_ReportJob')
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Is_SysCol, Remark)
    VALUES ('BS_ReportJob', N'报表异步导出任务', 1, N'BS 卡务中心结算与报表');
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BS_ReportSnapshot')
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Is_SysCol, Remark)
    VALUES ('BS_ReportSnapshot', N'报表月结快照', 1, N'BS 卡务中心结算与报表');
GO
/*---------- 18.8 状态字典值（BM_REPORT_STATUS；BM_CARD_STATE 沿用 CS 既有定义，不重复登记） ----------*/
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_REPORT_STATUS' AND Dict_Id = '0')
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
    VALUES ('BM_REPORT_STATUS', '报表任务状态', '0', '排队', 1, 'BS卡务中心结算与报表');
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_REPORT_STATUS' AND Dict_Id = '1')
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
    VALUES ('BM_REPORT_STATUS', '报表任务状态', '1', '生成中', 1, 'BS卡务中心结算与报表');
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_REPORT_STATUS' AND Dict_Id = '2')
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
    VALUES ('BM_REPORT_STATUS', '报表任务状态', '2', '成功', 1, 'BS卡务中心结算与报表');
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_REPORT_STATUS' AND Dict_Id = '3')
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
    VALUES ('BM_REPORT_STATUS', '报表任务状态', '3', '失败', 1, 'BS卡务中心结算与报表');
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_REPORT_STATUS' AND Dict_Id = '4')
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
    VALUES ('BM_REPORT_STATUS', '报表任务状态', '4', '取消', 1, 'BS卡务中心结算与报表');
GO

/*==============================================================================
  第 19 节  CS 既有对象缺陷兼容修复
  原则：只放宽长度，不改语义、不改列名、不改列顺序、不动任何 CS 表结构。
  - st_fn_PersonTransStat 的返回表 Dept_Name 原为 varchar(50)，
    而 ST_Department.Dept_Name 为 varchar(100)，实际数据（含班次前缀的部门名）
    最长 57 字节；排序规则 Chinese_PRC_CI_AS 下 1 个汉字占 2 字节，
    UPDATE @TranStat 时必然报「将截断字符串或二进制数据」，
    连带会计出纳报表、账户余额表历史月份、资金明细报表全部 500。
  - 修复：把 Dept_Name 放宽到 varchar(100)，与源表一致。
  - 重新导入 CS 安装盘脚本（ST_CreateObject.SQL）会覆盖回 varchar(50)，
    因此每次升级都执行本节；脚本按列宽判断，已放宽时自动跳过，可重复执行。
==============================================================================*/
IF OBJECT_ID('dbo.st_fn_PersonTransStat') IS NOT NULL
   AND EXISTS (SELECT 1 FROM sys.columns
                WHERE object_id = OBJECT_ID('dbo.st_fn_PersonTransStat')
                  AND name = 'Dept_Name' AND max_length < 100)
BEGIN
    EXEC(N'ALTER function dbo.st_fn_PersonTransStat

(@PersonID int,

@DateBgn DateTime,

@DateEnd DateTime,

@DeptNo varchar(50))

returns @TranStat table(Person_ID INT,Person_No varchar(30),Person_Name varchar(50),Dept_ID int,Dept_No varchar(30),Dept_Name varchar(100),

Bgn_Fund Money,Consume_Fund Money,Supply_Fund Money,Subsidy_Fund Money,Transfer_Fund Money,Take_Fund Money,End_Fund  Money)

as

Begin

declare @TransTable table(Person_ID INT,Trans_Fund money,Trans_Type varchar(30),Trans_Time Datetime)

if (@PersonID=-1)

insert into @TranStat(Person_Id,Bgn_Fund,Consume_Fund,Supply_Fund,Subsidy_Fund,Transfer_Fund,Take_Fund,End_Fund) Select Person_ID,0,0,0,0,0,0,0 From ST_Person

else

insert into @TranStat(Person_Id,Bgn_Fund,Consume_Fund,Supply_Fund,Subsidy_Fund,Transfer_Fund,Take_Fund,End_Fund) Select Person_ID,0,0,0,0,0,0,0 From ST_Person where Person_ID=@PersonID

if isnull(@DeptNo,'''')<>''''

delete from @TranStat where Person_ID not in (select Person_ID from ST_Person sp inner join ST_Department sd on sp.Dept_ID=sd.Dept_ID where sd.Dept_No like @DeptNo+''%'' )

insert into @TransTable(Person_ID,Trans_Fund,Trans_Type,Trans_Time)

Select Person_ID,-1*Consume_Fund Trans_Fund,CAST(''消费'' as varchar(30)) Trans_Type,Consume_Time Trans_Time From XF_Consume where Consume_Time<= @DateEnd And Person_ID in (select Person_ID from @TranStat)

Union All

Select Person_ID,-1*Consume_Fund,''消费'',Consume_Time Trans_Time From XF_ConsumeHistory where Consume_Time<= @DateEnd  And Person_ID in (select Person_ID from @TranStat)

--union all

--Select Person_ID,-1*Consume_Fund,''消费'',Consume_Time From XF_ConsumeTemp where Is_Commited=0 and Consume_Time<= @DateEnd  And Person_ID in (select Person_ID from @TranStat)

union all

select Person_ID,Supply_Fund,''充值'',Supply_Date from ST_SupplyFund where Supply_Date<= @DateEnd  And Person_ID in (select Person_ID from @TranStat)

union all

select Person_ID,Supply_Fund,''充值'',Supply_Date from ST_SupplyFundHistory where Supply_Date<= @DateEnd  And Person_ID in (select Person_ID from @TranStat)

union all

select Person_ID,Subsidy_Fund,''补贴'',Subsidy_Date from ST_Subsidy  where Subsidy_Date<= @DateEnd  And Person_ID in (select Person_ID from @TranStat)

union all

select Person_ID,Subsidy_Fund,''补贴'',Subsidy_Date from ST_SubsidyHistory  where Subsidy_Date<= @DateEnd  And Person_ID in (select Person_ID from @TranStat)

union all

select Person_ID,-1*Transfer_Fund,''转帐'',Transfer_Date from ST_TransferAccount where Transfer_Date<= @DateEnd  And Person_ID in (select Person_ID from @TranStat)

union all

select Person_ID,-1*Transfer_Fund,''转帐'',Transfer_Date from ST_TransferAccountHistory where Transfer_Date<= @DateEnd  And Person_ID in (select Person_ID from @TranStat)

union all

select Person_ID,-1*Take_Fund,''取款'',Take_Date from ST_TakeFund where Take_Date <= @DateEnd  And Person_ID in (select Person_ID from @TranStat)

union all

select Person_ID,-1*Take_Fund,''取款'',Take_Date from ST_TakeFundHistory where Take_Date <= @DateEnd  And Person_ID in (select Person_ID from @TranStat)

union all

select Person_ID,-1*Back_Fund,''销卡退金额'',Del_Date from ST_DeleteCard where Del_Date <= @DateEnd  And Person_ID in (select Person_ID from @TranStat)

union all

select Person_ID,-1*Back_Fund,''销卡退金额'',Del_Date from ST_DeleteCardHistory where Del_Date <= @DateEnd  And Person_ID in (select Person_ID from @TranStat)

--更新交易汇总

update @TranStat set Consume_Fund=t.Consume_Fund,Supply_Fund=t.Supply_Fund,Subsidy_Fund=t.Subsidy_Fund,

Transfer_Fund=t.Transfer_Fund,Take_Fund=t.Take_Fund from @TranStat ts,

(

select sum(case when Trans_Type=''消费'' then Trans_Fund else 0 end) Consume_Fund,

sum(case when Trans_Type=''充值'' then Trans_Fund else 0 end) Supply_Fund,

sum(case when Trans_Type=''补贴'' then Trans_Fund else 0 end) Subsidy_Fund,

sum(case when Trans_Type=''转帐'' then Trans_Fund else 0 end) Transfer_Fund,

sum(case when Trans_Type=''取款'' then Trans_Fund else 0 end) Take_Fund,

Person_ID

from @TransTable where Trans_Time between @DateBgn and @DateEnd group by Person_ID

) t where t.Person_ID=ts.Person_ID

--更新期初

update @TranStat set Bgn_Fund=t.Bgn_Fund from @TranStat ts,

(SELECT SUM(Trans_Fund) Bgn_Fund,Person_ID FROM @TransTable WHERE Trans_Time<@DateBgn GROUP BY Person_ID) t

where t.Person_ID=ts.Person_ID

--更新期末

update @TranStat set End_Fund=t.End_Fund from @TranStat ts,

(SELECT SUM(Trans_Fund) End_Fund,Person_ID FROM @TransTable WHERE Trans_Time<= @DateEnd GROUP BY Person_ID) t

where t.Person_ID=ts.Person_ID

--显示信息

update @TranStat set Dept_ID=sd.Dept_ID,Dept_No=sd.Dept_No,Dept_Name=sd.Dept_Name,

Person_No=sp.Person_No,Person_Name=sp.Person_Name

from @TranStat ts,ST_Department sd,ST_Person sp

where sp.Person_ID=ts.person_id and sd.Dept_ID=sp.Dept_ID

return

END');
    PRINT N'[BS] st_fn_PersonTransStat.Dept_Name 已由 varchar(50) 放宽为 varchar(100)';
END
ELSE
    PRINT N'[BS] st_fn_PersonTransStat 不存在或 Dept_Name 已是 varchar(100)，跳过。';
GO

/*==============================================================================
  第 20 节 卡务中心 - 日志与维护
  依据：《人脸通BS系统-卡务中心-日志与维护详细设计文档》第九章
  原则：复用为主、新增为辅。本模块只新增 1 张归档表（另 2 张已在第 13 节建立）、
        2 个索引、5 条菜单、10 个权限码、7 个参数与 2 组字典；不新增任何业务表。
  幂等：全部 OBJECT_ID / NOT EXISTS 判断，不含 DROP / TRUNCATE。
==============================================================================*/

/*---------- 20.1 同步日志归档表（操作/登录归档表见第 13 节） ----------*/
IF OBJECT_ID(N'dbo.BS_SyncLogArchive', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_SyncLogArchive (
        ID_KEY        BIGINT        NOT NULL,
        Task_Code     VARCHAR(50)   NULL,
        Sync_Type     VARCHAR(30)   NOT NULL,
        Direction     VARCHAR(10)   NULL,
        Target        VARCHAR(100)  NULL,
        Target_Key    VARCHAR(50)   NULL,
        Status        TINYINT       NOT NULL,
        Message       VARCHAR(1000) NULL,
        Request_Body  NVARCHAR(MAX) NULL,
        Response_Body NVARCHAR(MAX) NULL,
        Retry_Count   INT           NOT NULL,
        Elapsed       INT           NULL,
        Trace_ID      VARCHAR(36)   NULL,
        Create_Time   DATETIME      NOT NULL,
        Finish_Time   DATETIME      NULL,
        Archive_Time  DATETIME      NOT NULL CONSTRAINT DF_BS_SyncLogArc_Time DEFAULT (GETDATE()),
        CONSTRAINT PK_BS_SyncLogArchive PRIMARY KEY CLUSTERED (ID_KEY, Archive_Time)
    );
END
GO
/* 主键保留原 ID_KEY（去掉 IDENTITY），保证归档后审计链与在线表对得上 */

/*---------- 20.2 查询索引（按类型/模块 + 时间倒序，对应两处最常见的列表查询） ----------*/
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_MaintJob_Type_Time' AND object_id = OBJECT_ID('dbo.BS_MaintJob'))
    CREATE INDEX IX_BS_MaintJob_Type_Time ON dbo.BS_MaintJob (Job_Type, Create_Time DESC) INCLUDE (Status, Create_User);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_OperLog_Module_Time' AND object_id = OBJECT_ID('dbo.BS_OperLog'))
    CREATE INDEX IX_BS_OperLog_Module_Time ON dbo.BS_OperLog (Module, Opt_Time DESC) INCLUDE (User_No, Action, Result);
GO
/* 不建在 Status 上：作业列表总是带类型，单列选择性太低 */

/*---------- 20.3 日志保留策略（登录 12 个月 / 操作 24 个月 / 同步 6 个月） ----------*/
IF OBJECT_ID(N'dbo.BS_LogPolicy', N'U') IS NOT NULL
BEGIN
    IF NOT EXISTS (SELECT 1 FROM dbo.BS_LogPolicy WHERE Log_Type = 'LOGIN')
        INSERT INTO dbo.BS_LogPolicy (Log_Type, Retain_Days, Archive_Enabled) VALUES ('LOGIN', 365, 1);
    IF NOT EXISTS (SELECT 1 FROM dbo.BS_LogPolicy WHERE Log_Type = 'OPER')
        INSERT INTO dbo.BS_LogPolicy (Log_Type, Retain_Days, Archive_Enabled) VALUES ('OPER', 730, 1);
    IF NOT EXISTS (SELECT 1 FROM dbo.BS_LogPolicy WHERE Log_Type = 'SYNC')
        INSERT INTO dbo.BS_LogPolicy (Log_Type, Retain_Days, Archive_Enabled) VALUES ('SYNC', 180, 1);
END
GO

/*---------- 20.4 卡务中心 - 日志与维护 菜单（父节点 9001，衔接 9104 报表段） ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 9001)
    INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
    VALUES (9001, 'BS', 'BS_CARD', N'卡务中心', 9000, 1, NULL, 10);
GO
DECLARE @CardMaintPages TABLE (
    Menu_ID INT NOT NULL,
    Menu_No VARCHAR(20) NOT NULL,
    Menu_Name NVARCHAR(20) NOT NULL,
    Form_Name VARCHAR(50) NOT NULL,
    Menu_Index TINYINT NOT NULL
);
INSERT INTO @CardMaintPages (Menu_ID, Menu_No, Menu_Name, Form_Name, Menu_Index) VALUES
    (910501, 'BS_CARD_MT_LOG',    N'系统日志管理', '/card/log',        1),
    (910502, 'BS_CARD_MT_BACKUP', N'数据备份',     '/card/backup',     2),
    (910503, 'BS_CARD_MT_CLEAN',  N'数据清理',     '/card/clean',      3),
    (910504, 'BS_CARD_MT_BLACK',  N'黑名单管理',   '/card/blacklist',  4),
    (910505, 'BS_CARD_MT_SETTLE', N'财务结算',     '/card/settlement', 5);
/* Menu_No 为 VARCHAR(20)：BS_CARD_MT_SETTLE 12 字符，留足余量 */
INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
SELECT p.Menu_ID, 'BS', p.Menu_No, p.Menu_Name, 9001, 1, p.Form_Name, p.Menu_Index
  FROM @CardMaintPages p
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo m WHERE m.Menu_ID = p.Menu_ID);
GO

/*---------- 20.5 权限位与权限码映射（10 个码：5 个查看 + 5 个执行/导出） ----------*/
DECLARE @CardMaintRights TABLE (
    Menu_ID INT NOT NULL,
    Right_ID CHAR(1) NOT NULL,
    Right_Name NVARCHAR(20) NOT NULL,
    Permission_Code VARCHAR(64) NOT NULL,
    Sort_No TINYINT NOT NULL
);
INSERT INTO @CardMaintRights (Menu_ID, Right_ID, Right_Name, Permission_Code, Sort_No) VALUES
    (910501, '0', N'查看',   'card:log:view',           1),
    (910501, '1', N'导出',   'card:log:export',         2),
    (910502, '0', N'查看',   'card:backup:view',        1),
    (910502, '1', N'执行',   'card:backup:exec',        2),
    (910503, '0', N'查看',   'card:clean:view',         1),
    (910503, '1', N'执行',   'card:clean:exec',         2),
    (910504, '0', N'查看',   'card:blacklist:view',     1),
    (910504, '1', N'编辑',   'card:blacklist:edit',     2),
    (910505, '0', N'查看',   'card:settlement:view',    1),
    (910505, '1', N'执行',   'card:settlement:exec',    2);
DECLARE @MtMenuId INT, @MtMenuNo VARCHAR(20);
DECLARE @MtRightId CHAR(1), @MtRightName NVARCHAR(20), @MtCode VARCHAR(64);
DECLARE mt_right_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT Menu_ID, Right_ID, Right_Name, Permission_Code FROM @CardMaintRights ORDER BY Menu_ID, Sort_No;
OPEN mt_right_cursor;
FETCH NEXT FROM mt_right_cursor INTO @MtMenuId, @MtRightId, @MtRightName, @MtCode;
WHILE @@FETCH_STATUS = 0
BEGIN
    SELECT @MtMenuNo = Menu_No FROM dbo.ST_MenuInfo WHERE Menu_ID = @MtMenuId;
    IF @MtMenuNo IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightValue WHERE Right_ID = @MtRightId AND Form_Name = @MtMenuNo)
            INSERT INTO dbo.ST_RightValue (Right_ID, Form_Name, Right_Name)
            VALUES (@MtRightId, @MtMenuNo, @MtRightName);
        IF NOT EXISTS (SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID = @MtMenuId AND Right_ID = @MtRightId)
            INSERT INTO dbo.BS_RightCodeMap (Menu_ID, Right_ID, Permission_Code, Api_Route, Remark)
            VALUES (@MtMenuId, @MtRightId, @MtCode, NULL, N'BS卡务中心日志与维护权限码');
    END
    FETCH NEXT FROM mt_right_cursor INTO @MtMenuId, @MtRightId, @MtRightName, @MtCode;
END
CLOSE mt_right_cursor;
DEALLOCATE mt_right_cursor;
/* 汇总每个菜单的权限位字符串 */
UPDATE ri
   SET ri.Right_Values = x.Rights
  FROM dbo.ST_RightInfo ri
  JOIN (
        SELECT Menu_ID, STUFF((SELECT '' + r.Right_ID
                                 FROM @CardMaintRights r
                                WHERE r.Menu_ID = c.Menu_ID
                                ORDER BY r.Right_ID
                                FOR XML PATH('')), 1, 0, '') AS Rights
          FROM @CardMaintRights c
         GROUP BY c.Menu_ID
       ) x ON x.Menu_ID = ri.Menu_ID;
INSERT INTO dbo.ST_RightInfo (Menu_ID, Form_Name, Right_Values, Remark)
SELECT x.Menu_ID, m.Menu_No, x.Rights, N'BS卡务中心日志与维护权限位'
  FROM (
        SELECT Menu_ID, STUFF((SELECT '' + r.Right_ID
                                 FROM @CardMaintRights r
                                WHERE r.Menu_ID = c.Menu_ID
                                ORDER BY r.Right_ID
                                FOR XML PATH('')), 1, 0, '') AS Rights
          FROM @CardMaintRights c
         GROUP BY c.Menu_ID
       ) x
  JOIN dbo.ST_MenuInfo m ON m.Menu_ID = x.Menu_ID
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_RightInfo ri WHERE ri.Menu_ID = x.Menu_ID);
/* 管理员角色默认拥有全部日志与维护权限位 */
UPDATE rr
   SET rr.Right_Values = ri.Right_Values
  FROM dbo.ST_RoleRight rr
  JOIN dbo.ST_RightInfo ri ON ri.Menu_ID = rr.Menu_ID
 WHERE rr.Role_No = 'Administrators'
   AND ri.Menu_ID IN (910501, 910502, 910503, 910504, 910505)
   AND ISNULL(rr.Right_Values, '') <> ri.Right_Values;
INSERT INTO dbo.ST_RoleRight (Role_No, Menu_ID, Right_Values)
SELECT 'Administrators', ri.Menu_ID, ri.Right_Values
  FROM dbo.ST_RightInfo ri
 WHERE ri.Menu_ID IN (910501, 910502, 910503, 910504, 910505)
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_RoleRight rr WHERE rr.Role_No = 'Administrators' AND rr.Menu_ID = ri.Menu_ID);
GO

/*---------- 20.6 配置项 ----------*/
/* 备份路径白名单：留空即禁止备份（文档 Q05 的默认处理），现场必须显式配置 */
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Backup.Path.Whitelist')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Backup.Path.Whitelist', '', N'备份目录白名单，多个用英文分号分隔；留空时禁止备份（40911）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Maintenance.Cleanup.MaxRows')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Maintenance.Cleanup.MaxRows', '2000000', N'单次清理允许的最大行数，超过返回 40915');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Maintenance.Settle.MinDays')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Maintenance.Settle.MinDays', '5', N'结算日必须早于今天的天数（CS uFinancialSettle 约束，不建议改小）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Maintenance.Backup.ValidHours')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Maintenance.Backup.ValidHours', '24', N'清理要求最近一次成功备份在该小时数内，否则返回 40916');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Log.Archive.Enabled')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Log.Archive.Enabled', '1', N'日志归档开关：0 关闭、1 开启（BU_LogPolicy.Archive_Enabled 为逐类开关）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Log.Archive.BatchSize')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Log.Archive.BatchSize', '10000', N'归档单批迁移行数，单批一个事务，避免日志暴涨');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Log.Archive.Schedule')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Log.Archive.Schedule', '0 30 3 1 * ?', N'归档调度表达式（默认每月 1 日 03:30），由调度器 LOG_ARCHIVE 任务读取');
GO

/*---------- 20.7 状态字典（只影响展示文案，真实状态以数字为准） ----------*/
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
BEGIN
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_MAINT_JOBTYPE' AND Dict_Id = '1')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_MAINT_JOBTYPE', '维护作业类型', '1', '数据库备份', 1, 'BS卡务中心日志与维护');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_MAINT_JOBTYPE' AND Dict_Id = '2')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_MAINT_JOBTYPE', '维护作业类型', '2', '数据清理', 1, 'BS卡务中心日志与维护');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_MAINT_JOBTYPE' AND Dict_Id = '3')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_MAINT_JOBTYPE', '维护作业类型', '3', '财务结算', 1, 'BS卡务中心日志与维护');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_MAINT_JOBTYPE' AND Dict_Id = '4')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_MAINT_JOBTYPE', '维护作业类型', '4', '日志归档', 1, 'BS卡务中心日志与维护');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_MAINT_JOBTYPE' AND Dict_Id = '5')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_MAINT_JOBTYPE', '维护作业类型', '5', '索引重建', 1, 'BS卡务中心日志与维护');

    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_MAINT_STATUS' AND Dict_Id = '0')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_MAINT_STATUS', '维护作业状态', '0', '待执行', 1, 'BS卡务中心日志与维护');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_MAINT_STATUS' AND Dict_Id = '1')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_MAINT_STATUS', '维护作业状态', '1', '执行中', 1, 'BS卡务中心日志与维护');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_MAINT_STATUS' AND Dict_Id = '2')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_MAINT_STATUS', '维护作业状态', '2', '成功', 1, 'BS卡务中心日志与维护');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_MAINT_STATUS' AND Dict_Id = '3')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_MAINT_STATUS', '维护作业状态', '3', '失败', 1, 'BS卡务中心日志与维护');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_MAINT_STATUS' AND Dict_Id = '4')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_MAINT_STATUS', '维护作业状态', '4', '取消', 1, 'BS卡务中心日志与维护');
END
GO

/*---------- 20.8 校验（执行后人工核对，不产生写入） ----------*/
-- SELECT Menu_ID, Menu_No, Menu_Name, Form_Name FROM dbo.ST_MenuInfo WHERE Menu_ID BETWEEN 910501 AND 910505;
-- SELECT COUNT(1) AS 权限码数 FROM dbo.BS_RightCodeMap WHERE Permission_Code LIKE 'card:log:%'
--    OR Permission_Code LIKE 'card:backup:%' OR Permission_Code LIKE 'card:clean:%'
--    OR Permission_Code LIKE 'card:blacklist:%' OR Permission_Code LIKE 'card:settlement:%';   -- 期望 10
-- SELECT name FROM sys.indexes WHERE name IN ('IX_BS_MaintJob_Type_Time','IX_BS_OperLog_Module_Time');
-- SELECT Log_Type, Retain_Days FROM dbo.BS_LogPolicy ORDER BY Log_Type;                          -- 期望 LOGIN/OPER/SYNC
/*---------- 20.9 回退（危险，需先导出归档表） ----------*/
-- DELETE FROM dbo.ST_MenuInfo WHERE Menu_ID BETWEEN 910501 AND 910505 AND System_No = 'BS';
-- DELETE FROM dbo.BS_RightCodeMap WHERE Right_Code IN (...);  -- 见文档 9.7 的完整清单
-- DROP TABLE dbo.BS_SyncLogArchive;
-- DROP INDEX IX_BS_MaintJob_Type_Time ON dbo.BS_MaintJob;
-- DROP INDEX IX_BS_OperLog_Module_Time ON dbo.BS_OperLog;
GO

/*==============================================================================
  第 21 节 消费管理 - 基础资料
  依据：《人脸通BS系统-消费管理-基础资料详细设计文档》第四章至第十五章
  原则：只增不删。复用 11 张 CS 基础主表、5 张折扣区间子表、3 张只读引用表；
        新增 8 张 BS_ 表、16 个可空列、3 个只读视图、6 个索引、10 条菜单与 41 个权限码。
  幂等：全部 OBJECT_ID / COL_LENGTH / NOT EXISTS 判断，不含 DROP / TRUNCATE / 数据删除。
==============================================================================*/

/*---------- 21.1 区域与食堂（场所）扩展表 ----------*/
IF OBJECT_ID(N'dbo.BS_AreaExt', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_AreaExt
    (
        Area_No        varchar(12)  NOT NULL,
        Level_Flag     tinyint      NOT NULL CONSTRAINT DF_BS_AreaExt_Level  DEFAULT (2),
        Cost_Center    varchar(20)  NULL,
        Update_User    varchar(20)  NULL,
        Update_Time    datetime     NULL,
        CONSTRAINT PK_BS_AreaExt PRIMARY KEY CLUSTERED (Area_No ASC),
        CONSTRAINT CK_BS_AreaExt_Level CHECK (Level_Flag IN (1, 2))
    );
END
GO
/* Level_Flag 为 1 时 Area_No 存区域编号，为 2 时存食堂（场所）编号，一张表承载两级扩展 */
/* 兼容现场已存在的旧结构表：缺列则补（幂等），避免后续索引/接口引用不存在列 */
IF OBJECT_ID(N'dbo.BS_AreaExt', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH('dbo.BS_AreaExt','Level_Flag') IS NULL
        ALTER TABLE dbo.BS_AreaExt ADD Level_Flag tinyint NOT NULL CONSTRAINT DF_BS_AreaExt_Fix_Level DEFAULT (2);
    IF COL_LENGTH('dbo.BS_AreaExt','Cost_Center') IS NULL
        ALTER TABLE dbo.BS_AreaExt ADD Cost_Center varchar(20) NULL;
    IF COL_LENGTH('dbo.BS_AreaExt','Update_User') IS NULL
        ALTER TABLE dbo.BS_AreaExt ADD Update_User varchar(20) NULL;
    IF COL_LENGTH('dbo.BS_AreaExt','Update_Time') IS NULL
        ALTER TABLE dbo.BS_AreaExt ADD Update_Time datetime NULL;
END
GO

/*---------- 21.2 菜品与商品扩展表 ----------*/
IF OBJECT_ID(N'dbo.BS_WareExt', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_WareExt
    (
        Ware_ID        int           NOT NULL,
        System_No      varchar(10)   NOT NULL,
        Is_Py_Locked   bit           NOT NULL CONSTRAINT DF_BS_WareExt_PyLock DEFAULT (0),
        Alias_Name     varchar(50)   NULL,
        Pack_Size      decimal(10,3) NULL,
        Update_User    varchar(20)   NULL,
        Update_Time    datetime      NULL,
        CONSTRAINT PK_BS_WareExt PRIMARY KEY CLUSTERED (Ware_ID ASC, System_No ASC)
    );
END
GO

/*---------- 21.3 终端扩展表 ----------*/
IF OBJECT_ID(N'dbo.BS_MocExt', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_MocExt
    (
        MOC_No          varchar(6)   NOT NULL,
        Is_Enabled      bit          NOT NULL CONSTRAINT DF_BS_MocExt_Enabled DEFAULT (1),
        Online_Status   tinyint      NOT NULL CONSTRAINT DF_BS_MocExt_Online  DEFAULT (0),
        Last_Heartbeat  datetime     NULL,
        Fw_Version      varchar(30)  NULL,
        Face_Capacity   int          NULL,
        Face_Count      int          NULL,
        Sync_Policy     tinyint      NOT NULL CONSTRAINT DF_BS_MocExt_Policy  DEFAULT (0),
        Sync_Interval   int          NULL,
        Sync_Lock       tinyint      NOT NULL CONSTRAINT DF_BS_MocExt_Lock    DEFAULT (0),
        BS_Remark       varchar(200) NULL,
        Update_User     varchar(20)  NULL,
        Update_Time     datetime     NULL,
        CONSTRAINT PK_BS_MocExt PRIMARY KEY CLUSTERED (MOC_No ASC),
        CONSTRAINT CK_BS_MocExt_Online CHECK (Online_Status IN (0, 1, 2)),
        CONSTRAINT CK_BS_MocExt_Policy CHECK (Sync_Policy IN (0, 1, 2))
    );
END
GO
/* Sync_Lock：0 空闲、1 人员下发中、2 参数下发中，仅用于并发控制，不进入页面字段 */

/*---------- 21.4 餐别消费模式扩展表 ----------*/
IF OBJECT_ID(N'dbo.BS_MocModeExt', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_MocModeExt
    (
        ID_KEY         bigint       NOT NULL,
        Discount_Rate  tinyint      NULL,
        Limit_Times    int          NULL,
        Limit_Fund     money        NULL,
        Update_User    varchar(20)  NULL,
        Update_Time    datetime     NULL,
        CONSTRAINT PK_BS_MocModeExt PRIMARY KEY CLUSTERED (ID_KEY ASC),
        CONSTRAINT CK_BS_MocModeExt_Rate CHECK (Discount_Rate IS NULL OR Discount_Rate BETWEEN 0 AND 100)
    );
END
GO

/*---------- 21.5 基础资料变更留痕表 ----------*/
IF OBJECT_ID(N'dbo.BS_ConsumeBasicLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_ConsumeBasicLog
    (
        Log_ID        bigint IDENTITY(1,1) NOT NULL,
        Resource_Type varchar(50)  NOT NULL CONSTRAINT DF_BS_CBasicLog_ResourceType DEFAULT (''),
        Table_Name    varchar(50)  NOT NULL,
        Key_Value     varchar(100) NOT NULL,
        Action_Type   varchar(10)  NOT NULL,
        Field_Name    varchar(50)  NULL,
        Before_Value  nvarchar(400) NULL,
        After_Value   nvarchar(400) NULL,
        Operator      varchar(20)  NULL,
        Oper_Time     datetime     NOT NULL CONSTRAINT DF_BS_CBasicLog_Time DEFAULT (getdate()),
        Client_Ip     varchar(40)  NULL,
        Remark        nvarchar(200) NULL,
        CONSTRAINT PK_BS_ConsumeBasicLog PRIMARY KEY CLUSTERED (Log_ID ASC),
        CONSTRAINT CK_BS_CBasicLog_Action CHECK (Action_Type IN ('CREATE','UPDATE','DELETE','STATUS','IMPORT','SYNC'))
    );
END
GO
/* 兼容现场已存在的旧结构表：缺列则补（幂等），避免后续索引/接口引用不存在列 */
IF OBJECT_ID(N'dbo.BS_ConsumeBasicLog', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH('dbo.BS_ConsumeBasicLog','Resource_Type') IS NULL
        ALTER TABLE dbo.BS_ConsumeBasicLog ADD Resource_Type varchar(50) NOT NULL CONSTRAINT DF_BS_CBasicLog_ResourceType DEFAULT ('');
    IF COL_LENGTH('dbo.BS_ConsumeBasicLog','Table_Name') IS NULL
        ALTER TABLE dbo.BS_ConsumeBasicLog ADD Table_Name varchar(50) NOT NULL CONSTRAINT DF_BS_CBasicLog_Fix_Table DEFAULT ('');
    IF COL_LENGTH('dbo.BS_ConsumeBasicLog','Key_Value') IS NULL
        ALTER TABLE dbo.BS_ConsumeBasicLog ADD Key_Value varchar(100) NOT NULL CONSTRAINT DF_BS_CBasicLog_Fix_Key DEFAULT ('');
    IF COL_LENGTH('dbo.BS_ConsumeBasicLog','Action_Type') IS NULL
        ALTER TABLE dbo.BS_ConsumeBasicLog ADD Action_Type varchar(10) NOT NULL CONSTRAINT DF_BS_CBasicLog_Fix_Action DEFAULT ('UPDATE');
    IF COL_LENGTH('dbo.BS_ConsumeBasicLog','Field_Name') IS NULL
        ALTER TABLE dbo.BS_ConsumeBasicLog ADD Field_Name varchar(50) NULL;
    IF COL_LENGTH('dbo.BS_ConsumeBasicLog','Before_Value') IS NULL
        ALTER TABLE dbo.BS_ConsumeBasicLog ADD Before_Value nvarchar(400) NULL;
    IF COL_LENGTH('dbo.BS_ConsumeBasicLog','After_Value') IS NULL
        ALTER TABLE dbo.BS_ConsumeBasicLog ADD After_Value nvarchar(400) NULL;
    IF COL_LENGTH('dbo.BS_ConsumeBasicLog','Operator') IS NULL
        ALTER TABLE dbo.BS_ConsumeBasicLog ADD Operator varchar(20) NULL;
    IF COL_LENGTH('dbo.BS_ConsumeBasicLog','Oper_Time') IS NULL
        ALTER TABLE dbo.BS_ConsumeBasicLog ADD Oper_Time datetime NOT NULL CONSTRAINT DF_BS_CBasicLog_Fix_Time DEFAULT (getdate());
    IF COL_LENGTH('dbo.BS_ConsumeBasicLog','Client_Ip') IS NULL
        ALTER TABLE dbo.BS_ConsumeBasicLog ADD Client_Ip varchar(40) NULL;
    IF COL_LENGTH('dbo.BS_ConsumeBasicLog','Remark') IS NULL
        ALTER TABLE dbo.BS_ConsumeBasicLog ADD Remark nvarchar(200) NULL;
END
GO

/* 兼容现场旧表：所有 NOT NULL 且无默认值的列补 DEFAULT，避免 INSERT 报 515（Resource_Type 等） */
IF OBJECT_ID(N'dbo.BS_ConsumeBasicLog', N'U') IS NOT NULL
BEGIN
    DECLARE @cblSql nvarchar(max) = N'';
    SELECT @cblSql = @cblSql
        + N'ALTER TABLE dbo.BS_ConsumeBasicLog ADD CONSTRAINT '
        + QUOTENAME(N'DF_BS_CBasicLog_' + c.name + N'_Fix')
        + N' DEFAULT (' + CASE WHEN t.name = 'uniqueidentifier' THEN N'NEWID()' ELSE N'''''' END + N') FOR '
        + QUOTENAME(c.name) + N';'
    FROM sys.columns c
    JOIN sys.types t ON c.user_type_id = t.user_type_id
    WHERE c.object_id = OBJECT_ID(N'dbo.BS_ConsumeBasicLog')
      AND c.is_nullable = 0
      AND c.is_identity = 0
      AND c.is_computed = 0
      AND t.name NOT IN ('timestamp', 'rowversion')
      AND NOT EXISTS (
          SELECT 1 FROM sys.default_constraints dc
          WHERE dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id)
      AND NOT EXISTS (
          SELECT 1 FROM sys.default_constraints dc
          WHERE dc.name = N'DF_BS_CBasicLog_' + c.name + N'_Fix');
    IF LEN(@cblSql) > 0 EXEC sp_executesql @cblSql;
END
GO

/*---------- 21.6 下发任务表 ----------*/
IF OBJECT_ID(N'dbo.BS_TerminalSyncTask', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_TerminalSyncTask
    (
        Task_No       varchar(30)  NOT NULL,
        Sync_Type     varchar(20)  NOT NULL,
        Source_Table  varchar(50)  NULL,
        Source_Key    varchar(100) NULL,
        Moc_Total     int          NOT NULL CONSTRAINT DF_BS_TST_Task_MocTotal DEFAULT (0),
        Success_Count int          NOT NULL CONSTRAINT DF_BS_TST_Task_Succ DEFAULT (0),
        Fail_Count    int          NOT NULL CONSTRAINT DF_BS_TST_Task_Fail DEFAULT (0),
        Status        tinyint      NOT NULL CONSTRAINT DF_BS_TST_Task_Status DEFAULT (0),
        Create_User   varchar(20)  NULL,
        Create_Time   datetime     NOT NULL CONSTRAINT DF_BS_TST_Task_Create DEFAULT (getdate()),
        Finish_Time   datetime     NULL,
        Remark        nvarchar(200) NULL,
        CONSTRAINT PK_BS_TerminalSyncTask PRIMARY KEY CLUSTERED (Task_No ASC),
        CONSTRAINT CK_BS_TST_Task_Status CHECK (Status IN (0,1,2,3,4,5))
    );
END
GO
/* 兼容现场已存在的旧结构表：缺列则补（幂等），避免后续索引/接口引用不存在列 */
IF OBJECT_ID(N'dbo.BS_TerminalSyncTask', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH('dbo.BS_TerminalSyncTask','Task_No') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncTask ADD Task_No varchar(30) NOT NULL CONSTRAINT DF_BS_TST_Fix_TaskNo DEFAULT ('');
    IF COL_LENGTH('dbo.BS_TerminalSyncTask','Sync_Type') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncTask ADD Sync_Type varchar(20) NOT NULL CONSTRAINT DF_BS_TST_Fix_SyncType DEFAULT ('');
    IF COL_LENGTH('dbo.BS_TerminalSyncTask','Source_Table') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncTask ADD Source_Table varchar(50) NULL;
    IF COL_LENGTH('dbo.BS_TerminalSyncTask','Source_Key') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncTask ADD Source_Key varchar(100) NULL;
    IF COL_LENGTH('dbo.BS_TerminalSyncTask','Moc_Total') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncTask ADD Moc_Total int NOT NULL CONSTRAINT DF_BS_TST_Fix_MocTotal DEFAULT (0);
    IF COL_LENGTH('dbo.BS_TerminalSyncTask','Success_Count') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncTask ADD Success_Count int NOT NULL CONSTRAINT DF_BS_TST_Fix_Succ DEFAULT (0);
    IF COL_LENGTH('dbo.BS_TerminalSyncTask','Fail_Count') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncTask ADD Fail_Count int NOT NULL CONSTRAINT DF_BS_TST_Fix_Fail DEFAULT (0);
    IF COL_LENGTH('dbo.BS_TerminalSyncTask','Status') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncTask ADD Status tinyint NOT NULL CONSTRAINT DF_BS_TST_Fix_Status DEFAULT (0);
    IF COL_LENGTH('dbo.BS_TerminalSyncTask','Create_User') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncTask ADD Create_User varchar(20) NULL;
    IF COL_LENGTH('dbo.BS_TerminalSyncTask','Create_Time') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncTask ADD Create_Time datetime NOT NULL CONSTRAINT DF_BS_TST_Fix_Create DEFAULT (getdate());
    IF COL_LENGTH('dbo.BS_TerminalSyncTask','Finish_Time') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncTask ADD Finish_Time datetime NULL;
    IF COL_LENGTH('dbo.BS_TerminalSyncTask','Remark') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncTask ADD Remark nvarchar(200) NULL;
END
GO

/*---------- 21.7 下发明细表 ----------*/
IF OBJECT_ID(N'dbo.BS_TerminalSyncItem', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_TerminalSyncItem
    (
        Item_ID       bigint IDENTITY(1,1) NOT NULL,
        Task_No       varchar(30)  NOT NULL,
        MOC_No        varchar(6)   NOT NULL,
        Status        tinyint      NOT NULL CONSTRAINT DF_BS_TSI_Status DEFAULT (0),
        Retry_Count   tinyint      NOT NULL CONSTRAINT DF_BS_TSI_Retry  DEFAULT (0),
        Start_Time    datetime     NULL,
        Finish_Time   datetime     NULL,
        Cost_Ms       int          NULL,
        Error_Code    varchar(30)  NULL,
        Error_Msg     nvarchar(300) NULL,
        CONSTRAINT PK_BS_TerminalSyncItem PRIMARY KEY CLUSTERED (Item_ID ASC),
        CONSTRAINT CK_BS_TSI_Status CHECK (Status IN (0,1,2,3,4,5))
    );
END
GO
/* 兼容现场已存在的旧结构表：缺列则补（幂等），Task_No 为索引与接口必需列 */
IF OBJECT_ID(N'dbo.BS_TerminalSyncItem', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH('dbo.BS_TerminalSyncItem','Task_No') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncItem ADD Task_No varchar(30) NOT NULL CONSTRAINT DF_BS_TSI_Fix_TaskNo DEFAULT ('');
    IF COL_LENGTH('dbo.BS_TerminalSyncItem','MOC_No') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncItem ADD MOC_No varchar(6) NOT NULL CONSTRAINT DF_BS_TSI_Fix_MocNo DEFAULT ('');
    IF COL_LENGTH('dbo.BS_TerminalSyncItem','Status') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncItem ADD Status tinyint NOT NULL CONSTRAINT DF_BS_TSI_Fix_Status DEFAULT (0);
    IF COL_LENGTH('dbo.BS_TerminalSyncItem','Retry_Count') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncItem ADD Retry_Count tinyint NOT NULL CONSTRAINT DF_BS_TSI_Fix_Retry DEFAULT (0);
    IF COL_LENGTH('dbo.BS_TerminalSyncItem','Start_Time') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncItem ADD Start_Time datetime NULL;
    IF COL_LENGTH('dbo.BS_TerminalSyncItem','Finish_Time') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncItem ADD Finish_Time datetime NULL;
    IF COL_LENGTH('dbo.BS_TerminalSyncItem','Cost_Ms') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncItem ADD Cost_Ms int NULL;
    IF COL_LENGTH('dbo.BS_TerminalSyncItem','Error_Code') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncItem ADD Error_Code varchar(30) NULL;
    IF COL_LENGTH('dbo.BS_TerminalSyncItem','Error_Msg') IS NULL
        ALTER TABLE dbo.BS_TerminalSyncItem ADD Error_Msg nvarchar(300) NULL;
END
GO
/* 两表状态机一致：0 待下发、1 下发中、2 成功、3 失败、4 取消、5 待人工 */

/*---------- 21.8 生物识别下发批次表 ----------*/
IF OBJECT_ID(N'dbo.BS_BioSyncLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_BioSyncLog
    (
        Log_ID        bigint IDENTITY(1,1) NOT NULL,
        MOC_No        varchar(6)   NOT NULL,
        Batch_No      varchar(30)  NOT NULL,
        Op_Type       tinyint      NOT NULL,
        Person_Total  int          NOT NULL CONSTRAINT DF_BS_BioLog_Total DEFAULT (0),
        Success_Count int          NOT NULL CONSTRAINT DF_BS_BioLog_Succ  DEFAULT (0),
        Fail_Count    int          NOT NULL CONSTRAINT DF_BS_BioLog_Fail  DEFAULT (0),
        Start_Time    datetime     NOT NULL CONSTRAINT DF_BS_BioLog_Start DEFAULT (getdate()),
        End_Time      datetime     NULL,
        Detail        nvarchar(max) NULL,
        Operator      varchar(20)  NULL,
        CONSTRAINT PK_BS_BioSyncLog PRIMARY KEY CLUSTERED (Log_ID ASC),
        CONSTRAINT CK_BS_BioLog_OpType CHECK (Op_Type IN (1,2,3,4))
    );
END
GO
/* 兼容现场已存在的旧结构表：缺列则补（幂等），避免后续索引/接口引用不存在列 */
IF OBJECT_ID(N'dbo.BS_BioSyncLog', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH('dbo.BS_BioSyncLog','MOC_No') IS NULL
        ALTER TABLE dbo.BS_BioSyncLog ADD MOC_No varchar(6) NOT NULL CONSTRAINT DF_BS_BioLog_Fix_Moc DEFAULT ('');
    IF COL_LENGTH('dbo.BS_BioSyncLog','Batch_No') IS NULL
        ALTER TABLE dbo.BS_BioSyncLog ADD Batch_No varchar(30) NOT NULL CONSTRAINT DF_BS_BioLog_Fix_Batch DEFAULT ('');
    IF COL_LENGTH('dbo.BS_BioSyncLog','Op_Type') IS NULL
        ALTER TABLE dbo.BS_BioSyncLog ADD Op_Type tinyint NOT NULL CONSTRAINT DF_BS_BioLog_Fix_OpType DEFAULT (1);
    IF COL_LENGTH('dbo.BS_BioSyncLog','Person_Total') IS NULL
        ALTER TABLE dbo.BS_BioSyncLog ADD Person_Total int NOT NULL CONSTRAINT DF_BS_BioLog_Fix_Total DEFAULT (0);
    IF COL_LENGTH('dbo.BS_BioSyncLog','Success_Count') IS NULL
        ALTER TABLE dbo.BS_BioSyncLog ADD Success_Count int NOT NULL CONSTRAINT DF_BS_BioLog_Fix_Succ DEFAULT (0);
    IF COL_LENGTH('dbo.BS_BioSyncLog','Fail_Count') IS NULL
        ALTER TABLE dbo.BS_BioSyncLog ADD Fail_Count int NOT NULL CONSTRAINT DF_BS_BioLog_Fix_Fail DEFAULT (0);
    IF COL_LENGTH('dbo.BS_BioSyncLog','Start_Time') IS NULL
        ALTER TABLE dbo.BS_BioSyncLog ADD Start_Time datetime NOT NULL CONSTRAINT DF_BS_BioLog_Fix_Start DEFAULT (getdate());
    IF COL_LENGTH('dbo.BS_BioSyncLog','End_Time') IS NULL
        ALTER TABLE dbo.BS_BioSyncLog ADD End_Time datetime NULL;
    IF COL_LENGTH('dbo.BS_BioSyncLog','Detail') IS NULL
        ALTER TABLE dbo.BS_BioSyncLog ADD Detail nvarchar(max) NULL;
    IF COL_LENGTH('dbo.BS_BioSyncLog','Operator') IS NULL
        ALTER TABLE dbo.BS_BioSyncLog ADD Operator varchar(20) NULL;
END
GO

/*---------- 21.9 新增列（全部可空或带默认值，WITH VALUES 保证历史行立即生效） ----------*/
-- XF_Section：区域启停与排序
IF COL_LENGTH('dbo.XF_Section','BS_Is_Enable') IS NULL
    ALTER TABLE dbo.XF_Section ADD BS_Is_Enable bit NULL
        CONSTRAINT DF_XF_Section_Enable DEFAULT (1) WITH VALUES;
IF COL_LENGTH('dbo.XF_Section','BS_Sort_No') IS NULL
    ALTER TABLE dbo.XF_Section ADD BS_Sort_No int NULL
        CONSTRAINT DF_XF_Section_Sort DEFAULT (0) WITH VALUES;

-- XF_Area：食堂（场所）启停、排序、负责人与电话
IF COL_LENGTH('dbo.XF_Area','BS_Is_Enable') IS NULL
    ALTER TABLE dbo.XF_Area ADD BS_Is_Enable bit NULL
        CONSTRAINT DF_XF_Area_Enable DEFAULT (1) WITH VALUES;
IF COL_LENGTH('dbo.XF_Area','BS_Sort_No') IS NULL
    ALTER TABLE dbo.XF_Area ADD BS_Sort_No int NULL
        CONSTRAINT DF_XF_Area_Sort DEFAULT (0) WITH VALUES;
IF COL_LENGTH('dbo.XF_Area','BS_Manager') IS NULL
    ALTER TABLE dbo.XF_Area ADD BS_Manager varchar(20) NULL;
IF COL_LENGTH('dbo.XF_Area','BS_Tel') IS NULL
    ALTER TABLE dbo.XF_Area ADD BS_Tel varchar(35) NULL;

-- SF_Repast：餐别启停与排序
IF COL_LENGTH('dbo.SF_Repast','BS_Is_Enable') IS NULL
    ALTER TABLE dbo.SF_Repast ADD BS_Is_Enable bit NULL
        CONSTRAINT DF_SF_Repast_Enable DEFAULT (1) WITH VALUES;
IF COL_LENGTH('dbo.SF_Repast','BS_Sort_No') IS NULL
    ALTER TABLE dbo.SF_Repast ADD BS_Sort_No int NULL
        CONSTRAINT DF_SF_Repast_Sort DEFAULT (0) WITH VALUES;

-- XF_WareInfo：菜品/商品启停、排序、修改时间与图片时间
IF COL_LENGTH('dbo.XF_WareInfo','BS_Is_Enable') IS NULL
    ALTER TABLE dbo.XF_WareInfo ADD BS_Is_Enable bit NULL
        CONSTRAINT DF_XF_WareInfo_Enable DEFAULT (1) WITH VALUES;
IF COL_LENGTH('dbo.XF_WareInfo','BS_Sort_No') IS NULL
    ALTER TABLE dbo.XF_WareInfo ADD BS_Sort_No int NULL
        CONSTRAINT DF_XF_WareInfo_Sort DEFAULT (0) WITH VALUES;
IF COL_LENGTH('dbo.XF_WareInfo','BS_Update_Time') IS NULL
    ALTER TABLE dbo.XF_WareInfo ADD BS_Update_Time datetime NULL;
IF COL_LENGTH('dbo.XF_WareInfo','BS_Photo_Time') IS NULL
    ALTER TABLE dbo.XF_WareInfo ADD BS_Photo_Time datetime NULL;

-- XF_WareType：类别启停与排序
IF COL_LENGTH('dbo.XF_WareType','BS_Is_Enable') IS NULL
    ALTER TABLE dbo.XF_WareType ADD BS_Is_Enable bit NULL
        CONSTRAINT DF_XF_WareType_Enable DEFAULT (1) WITH VALUES;
IF COL_LENGTH('dbo.XF_WareType','BS_Sort_No') IS NULL
    ALTER TABLE dbo.XF_WareType ADD BS_Sort_No int NULL
        CONSTRAINT DF_XF_WareType_Sort DEFAULT (0) WITH VALUES;

-- LH_DiscountKind：打折方案启停
IF COL_LENGTH('dbo.LH_DiscountKind','BS_Is_Enable') IS NULL
    ALTER TABLE dbo.LH_DiscountKind ADD BS_Is_Enable bit NULL
        CONSTRAINT DF_LH_DiscountKind_Enable DEFAULT (1) WITH VALUES;

/*---------- XF_WareInWeek 食堂维度统一到 Area_No ----------
   背景：历史版本曾新增 BS_Area_No 承载食堂维度，而微信订餐端读取的是 Area_No，
   导致后台按食堂配置的菜谱在点餐端不可见。两列同为 varchar(12) 且口径一致，
   现统一为 Area_No：先把 BS_Area_No 的有值数据迁入 Area_No（仅在 Area_No 为空时写入，
   不覆盖已有值），再物理删除 BS_Area_No。可重复执行。
   注意：部分现场库从来没有 BS_Area_No 列，静态 SQL 会在编译期直接报“列名 BS_Area_No 无效”，
   因此 ADD/UPDATE/DROP 全部放进动态 SQL，只有列确实存在时才编译执行。 */
IF COL_LENGTH('dbo.XF_WareInWeek','Area_No') IS NULL
    EXEC sp_executesql N'ALTER TABLE dbo.XF_WareInWeek ADD Area_No varchar(12) NULL;';
IF COL_LENGTH('dbo.XF_WareInWeek','BS_Area_No') IS NOT NULL
BEGIN
    EXEC sp_executesql N'
        UPDATE dbo.XF_WareInWeek
           SET Area_No = BS_Area_No
         WHERE (Area_No IS NULL OR LEN(LTRIM(RTRIM(Area_No))) = 0)
           AND BS_Area_No IS NOT NULL AND LEN(LTRIM(RTRIM(BS_Area_No))) > 0;
        ALTER TABLE dbo.XF_WareInWeek DROP COLUMN BS_Area_No;
    ';
END
GO
/* 实施核对：SELECT COUNT(1) FROM dbo.XF_Section WHERE BS_Is_Enable IS NULL 应为 0，
   XF_Area / SF_Repast / XF_WareInfo / XF_WareType / LH_DiscountKind 同理 */

/*---------- 21.10 拼音码函数（对齐 CS 的 ChnToPY，取首字母供检索） ----------*/
/* 逐个汉字取首字母：以汉字为界按 Chinese_PRC 排序规则比较，字母数字原样保留。
   与 CS 的 UConverionPy 同一思路，覆盖一二级汉字，个别多音字可能与 CS 不同，
   仅作检索码使用，不影响业务口径。 */
IF OBJECT_ID(N'dbo.BS_PyInitial', N'FN') IS NULL
EXEC(N'CREATE FUNCTION dbo.BS_PyInitial(@ch NCHAR(1)) RETURNS CHAR(1)
AS
BEGIN
    IF @ch IS NULL RETURN ''''
    IF N''阿'' > @ch RETURN UPPER(@ch)
    RETURN CASE
        WHEN @ch < N''八'' THEN ''A''
        WHEN @ch < N''嚓'' THEN ''B''
        WHEN @ch < N''搭'' THEN ''C''
        WHEN @ch < N''蛾'' THEN ''D''
        WHEN @ch < N''发'' THEN ''E''
        WHEN @ch < N''噶'' THEN ''F''
        WHEN @ch < N''哈'' THEN ''G''
        WHEN @ch < N''击'' THEN ''H''
        WHEN @ch < N''喀'' THEN ''J''
        WHEN @ch < N''垃'' THEN ''K''
        WHEN @ch < N''妈'' THEN ''L''
        WHEN @ch < N''拿'' THEN ''M''
        WHEN @ch < N''哦'' THEN ''N''
        WHEN @ch < N''啪'' THEN ''O''
        WHEN @ch < N''期'' THEN ''P''
        WHEN @ch < N''然'' THEN ''Q''
        WHEN @ch < N''撒'' THEN ''R''
        WHEN @ch < N''塌'' THEN ''S''
        WHEN @ch < N''挖'' THEN ''T''
        WHEN @ch < N''昔'' THEN ''W''
        WHEN @ch < N''压'' THEN ''X''
        WHEN @ch < N''匝'' THEN ''Y''
        ELSE ''Z''
    END
END');
GO

IF OBJECT_ID(N'dbo.BS_ChnToPY', N'FN') IS NULL
EXEC(N'CREATE FUNCTION dbo.BS_ChnToPY(@text NVARCHAR(100)) RETURNS VARCHAR(30)
AS
BEGIN
    DECLARE @i INT = 1, @n INT, @result VARCHAR(30) = '''';
    IF @text IS NULL RETURN NULL
    SET @n = LEN(@text)
    WHILE @i <= @n AND LEN(@result) < 30
    BEGIN
        SET @result = @result + dbo.BS_PyInitial(SUBSTRING(@text, @i, 1))
        SET @i = @i + 1
    END
    RETURN @result
END');
GO

/*---------- 21.11 只读视图（减少列表页联表次数） ----------*/
IF OBJECT_ID(N'dbo.V_BS_WareWithType', N'V') IS NULL
EXEC(N'CREATE VIEW dbo.V_BS_WareWithType AS
    SELECT w.Ware_ID, w.System_No, w.Ware_No, w.Ware_Name, w.Ware_Price,
           w.Ware_Discount, w.Ware_Unit, w.Ware_Type, w.Ware_Bar_Code,
           t.Type_Name, e.Is_Py_Locked, e.Alias_Name,
           w.BS_Is_Enable, w.BS_Sort_No, w.BS_Update_Time
      FROM dbo.XF_WareInfo w
      LEFT JOIN dbo.XF_WareType t ON t.Type_No = w.Ware_Type
      LEFT JOIN dbo.BS_WareExt  e ON e.Ware_ID = w.Ware_ID AND e.System_No = w.System_No');
GO

IF OBJECT_ID(N'dbo.V_BS_MocWithArea', N'V') IS NULL
EXEC(N'CREATE VIEW dbo.V_BS_MocWithArea AS
    SELECT m.MOC_No, m.MOC_Name, m.System_No, m.Area_No, a.Area_Name, s.Sect_No, s.Sect_Name,
           m.KQ_UseType, m.KQ_MocType, m.IP_Addr, m.Addr485, m.Consume_Mode, m.Key_Type,
           m.Discount_Kind, m.Download_Status, m.Download_Time,
           x.Is_Enabled, x.Online_Status, x.Last_Heartbeat, x.Fw_Version, x.Face_Count, x.Face_Capacity
      FROM dbo.ST_MOC m
      LEFT JOIN dbo.XF_Area a ON a.Area_No = m.Area_No
      LEFT JOIN dbo.XF_Section s ON s.Sect_No = a.Sect_No
      LEFT JOIN dbo.BS_MocExt x ON x.MOC_No = m.MOC_No');
GO

IF OBJECT_ID(N'dbo.V_BS_AreaTree', N'V') IS NULL
EXEC(N'CREATE VIEW dbo.V_BS_AreaTree AS
    SELECT 1 AS Level_Flag, Sect_No AS Code, Sect_Name AS Name, CAST(NULL AS varchar(4)) AS Parent_Code
      FROM dbo.XF_Section
    UNION ALL
    SELECT 2, Area_No, Area_Name, Sect_No FROM dbo.XF_Area');
GO

/*---------- 21.12 索引（只建在新增表与可判定的查询路径上，不改 CS 既有索引） ----------*/
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_TSI_Status_Moc' AND object_id = OBJECT_ID('dbo.BS_TerminalSyncItem'))
   AND COL_LENGTH('dbo.BS_TerminalSyncItem','Task_No') IS NOT NULL
   AND COL_LENGTH('dbo.BS_TerminalSyncItem','MOC_No') IS NOT NULL
   AND COL_LENGTH('dbo.BS_TerminalSyncItem','Status') IS NOT NULL
    CREATE INDEX IX_BS_TSI_Status_Moc ON dbo.BS_TerminalSyncItem (Status, MOC_No) INCLUDE (Task_No);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_TSI_Task' AND object_id = OBJECT_ID('dbo.BS_TerminalSyncItem'))
   AND COL_LENGTH('dbo.BS_TerminalSyncItem','Task_No') IS NOT NULL
    CREATE INDEX IX_BS_TSI_Task ON dbo.BS_TerminalSyncItem (Task_No);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_TST_Status' AND object_id = OBJECT_ID('dbo.BS_TerminalSyncTask'))
   AND COL_LENGTH('dbo.BS_TerminalSyncTask','Status') IS NOT NULL
   AND COL_LENGTH('dbo.BS_TerminalSyncTask','Create_Time') IS NOT NULL
    CREATE INDEX IX_BS_TST_Status ON dbo.BS_TerminalSyncTask (Status, Create_Time DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_CBasicLog_Table_Key' AND object_id = OBJECT_ID('dbo.BS_ConsumeBasicLog'))
   AND COL_LENGTH('dbo.BS_ConsumeBasicLog','Table_Name') IS NOT NULL
   AND COL_LENGTH('dbo.BS_ConsumeBasicLog','Key_Value') IS NOT NULL
   AND COL_LENGTH('dbo.BS_ConsumeBasicLog','Oper_Time') IS NOT NULL
    CREATE INDEX IX_BS_CBasicLog_Table_Key ON dbo.BS_ConsumeBasicLog (Table_Name, Key_Value, Oper_Time DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_BioLog_Moc' AND object_id = OBJECT_ID('dbo.BS_BioSyncLog'))
   AND COL_LENGTH('dbo.BS_BioSyncLog','MOC_No') IS NOT NULL
   AND COL_LENGTH('dbo.BS_BioSyncLog','Start_Time') IS NOT NULL
    CREATE INDEX IX_BS_BioLog_Moc ON dbo.BS_BioSyncLog (MOC_No, Start_Time DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_AreaExt_Level' AND object_id = OBJECT_ID('dbo.BS_AreaExt'))
   AND COL_LENGTH('dbo.BS_AreaExt','Level_Flag') IS NOT NULL
    CREATE INDEX IX_BS_AreaExt_Level ON dbo.BS_AreaExt (Level_Flag);
GO

/*---------- 21.13 消费管理菜单（根 9002，分组 9003，基础资料十个叶子 900201–900210） ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 9002)
    INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Menu_Hint, Para_ID, Call_Mode, Form_Name,
                                 ShortKey, Menu_Index, Image_Index, Separator, InToolBar, Remark)
    VALUES (9002, 'BS', 'BS_XF', N'消费管理', N'消费管理', 9000, 1, NULL, NULL, 50, -1, 0, 0, NULL);
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 9003)
    INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Menu_Hint, Para_ID, Call_Mode, Form_Name,
                                 ShortKey, Menu_Index, Image_Index, Separator, InToolBar, Remark)
    VALUES (9003, 'BS', 'BS_XF_01', N'基础资料', N'基础资料', 9002, 1, NULL, NULL, 1, -1, 0, 0, NULL);
GO
/* Form_Name 存 BS 前端路由（与卡务中心各节一致），便于按菜单反查页面；
   设计文档原文写作 bs-consume 为统一标识，本库沿用既有约定存路径，语义等价 */
DECLARE @ConsumePages TABLE (
    Menu_ID INT NOT NULL,
    Menu_No VARCHAR(20) NOT NULL,
    Menu_Name NVARCHAR(20) NOT NULL,
    Form_Name VARCHAR(50) NOT NULL,
    Menu_Index TINYINT NOT NULL
);
INSERT INTO @ConsumePages (Menu_ID, Menu_No, Menu_Name, Form_Name, Menu_Index) VALUES
    (900201, 'BS_XF_0101', N'区域/食堂设置',       '/consume/area',       1),
    (900202, 'BS_XF_0102', N'餐别设置',            '/consume/repast',     2),
    (900203, 'BS_XF_0103', N'菜谱设置',            '/consume/menu',       3),
    (900204, 'BS_XF_0104', N'每日菜品设置',        '/consume/daily-dish', 4),
    (900205, 'BS_XF_0105', N'菜品与商品档案',      '/consume/ware',       5),
    (900206, 'BS_XF_0106', N'打折类型设置',        '/consume/discount',   6),
    (900207, 'BS_XF_0107', N'餐别消费模式设置',    '/consume/mode',       7),
    (900208, 'BS_XF_0108', N'终端机设置',          '/consume/terminal',   8),
    (900209, 'BS_XF_0109', N'键值设置',            '/consume/keyvalue',   9),
    (900210, 'BS_XF_0110', N'生物识别消费机管理',  '/consume/biometric', 10);
INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Menu_Hint, Para_ID, Call_Mode, Form_Name,
                             ShortKey, Menu_Index, Image_Index, Separator, InToolBar, Remark)
SELECT p.Menu_ID, 'BS', p.Menu_No, p.Menu_Name, p.Menu_Name, 9003, 1, p.Form_Name, NULL, p.Menu_Index, -1, 0, 0, NULL
  FROM @ConsumePages p
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo m WHERE m.Menu_ID = p.Menu_ID);
GO

/*---------- 21.14 权限位与权限码映射（41 个码：查询/新增/修改/删除/导入/导出/下发） ----------*/
DECLARE @ConsumeRights TABLE (
    Menu_ID INT NOT NULL,
    Right_ID CHAR(1) NOT NULL,
    Right_Name NVARCHAR(20) NOT NULL,
    Permission_Code VARCHAR(64) NOT NULL,
    Sort_No TINYINT NOT NULL
);
INSERT INTO @ConsumeRights (Menu_ID, Right_ID, Right_Name, Permission_Code, Sort_No) VALUES
    (900201, '0', N'查看',   'consume:area:view',         1),
    (900201, '1', N'新增',   'consume:area:create',       2),
    (900201, '2', N'修改',   'consume:area:update',       3),
    (900201, '3', N'删除',   'consume:area:delete',       4),
    (900202, '0', N'查看',   'consume:repast:view',       1),
    (900202, '1', N'新增',   'consume:repast:create',     2),
    (900202, '2', N'修改',   'consume:repast:update',     3),
    (900202, '3', N'删除',   'consume:repast:delete',     4),
    (900203, '0', N'查看',   'consume:menu:view',         1),
    (900203, '1', N'新增',   'consume:menu:create',       2),
    (900203, '2', N'修改',   'consume:menu:update',       3),
    (900203, '3', N'删除',   'consume:menu:delete',       4),
    (900203, '4', N'导入',   'consume:menu:import',       5),
    (900203, '5', N'导出',   'consume:menu:export',       6),
    (900204, '0', N'查看',   'consume:dailyDish:view',    1),
    (900204, '1', N'修改',   'consume:dailyDish:update',  2),
    (900205, '0', N'查看',   'consume:ware:view',         1),
    (900205, '1', N'新增',   'consume:ware:create',       2),
    (900205, '2', N'修改',   'consume:ware:update',       3),
    (900205, '3', N'删除',   'consume:ware:delete',       4),
    (900205, '4', N'导入',   'consume:ware:import',       5),
    (900205, '5', N'导出',   'consume:ware:export',       6),
    (900206, '0', N'查看',   'consume:discount:view',     1),
    (900206, '1', N'新增',   'consume:discount:create',   2),
    (900206, '2', N'修改',   'consume:discount:update',   3),
    (900206, '3', N'删除',   'consume:discount:delete',   4),
    (900207, '0', N'查看',   'consume:mode:view',         1),
    (900207, '1', N'新增',   'consume:mode:create',       2),
    (900207, '2', N'修改',   'consume:mode:update',       3),
    (900207, '3', N'删除',   'consume:mode:delete',       4),
    (900208, '0', N'查看',   'consume:terminal:view',     1),
    (900208, '1', N'新增',   'consume:terminal:create',   2),
    (900208, '2', N'修改',   'consume:terminal:update',   3),
    (900208, '3', N'删除',   'consume:terminal:delete',   4),
    (900208, '4', N'下发',   'consume:terminal:sync',     5),
    (900209, '0', N'查看',   'consume:keyvalue:view',     1),
    (900209, '1', N'新增',   'consume:keyvalue:create',   2),
    (900209, '2', N'修改',   'consume:keyvalue:update',   3),
    (900209, '3', N'删除',   'consume:keyvalue:delete',   4),
    (900210, '0', N'查看',   'consume:biometric:view',    1),
    (900210, '1', N'下发',   'consume:biometric:sync',    2);
DECLARE @CsMenuId INT, @CsMenuNo VARCHAR(20);
DECLARE @CsRightId CHAR(1), @CsRightName NVARCHAR(20), @CsCode VARCHAR(64);
DECLARE cs_right_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT Menu_ID, Right_ID, Right_Name, Permission_Code FROM @ConsumeRights ORDER BY Menu_ID, Sort_No;
OPEN cs_right_cursor;
FETCH NEXT FROM cs_right_cursor INTO @CsMenuId, @CsRightId, @CsRightName, @CsCode;
WHILE @@FETCH_STATUS = 0
BEGIN
    SELECT @CsMenuNo = Menu_No FROM dbo.ST_MenuInfo WHERE Menu_ID = @CsMenuId;
    IF @CsMenuNo IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightValue WHERE Right_ID = @CsRightId AND Form_Name = @CsMenuNo)
            INSERT INTO dbo.ST_RightValue (Right_ID, Form_Name, Right_Name)
            VALUES (@CsRightId, @CsMenuNo, @CsRightName);
        IF NOT EXISTS (SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID = @CsMenuId AND Right_ID = @CsRightId)
            INSERT INTO dbo.BS_RightCodeMap (Menu_ID, Right_ID, Permission_Code, Api_Route, Remark)
            VALUES (@CsMenuId, @CsRightId, @CsCode, NULL, N'BS消费管理基础资料权限码');
    END
    FETCH NEXT FROM cs_right_cursor INTO @CsMenuId, @CsRightId, @CsRightName, @CsCode;
END
CLOSE cs_right_cursor;
DEALLOCATE cs_right_cursor;
/* 汇总每个菜单的权限位字符串 */
UPDATE ri
   SET ri.Right_Values = x.Rights
  FROM dbo.ST_RightInfo ri
  JOIN (
        SELECT Menu_ID, STUFF((SELECT '' + r.Right_ID
                                 FROM @ConsumeRights r
                                WHERE r.Menu_ID = c.Menu_ID
                                ORDER BY r.Right_ID
                                FOR XML PATH('')), 1, 0, '') AS Rights
          FROM @ConsumeRights c
         GROUP BY c.Menu_ID
       ) x ON x.Menu_ID = ri.Menu_ID;
INSERT INTO dbo.ST_RightInfo (Menu_ID, Form_Name, Right_Values, Remark)
SELECT x.Menu_ID, m.Menu_No, x.Rights, N'BS消费管理基础资料权限位'
  FROM (
        SELECT Menu_ID, STUFF((SELECT '' + r.Right_ID
                                 FROM @ConsumeRights r
                                WHERE r.Menu_ID = c.Menu_ID
                                ORDER BY r.Right_ID
                                FOR XML PATH('')), 1, 0, '') AS Rights
          FROM @ConsumeRights c
         GROUP BY c.Menu_ID
       ) x
  JOIN dbo.ST_MenuInfo m ON m.Menu_ID = x.Menu_ID
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_RightInfo ri WHERE ri.Menu_ID = x.Menu_ID);
/* 管理员角色默认拥有全部基础资料权限位 */
UPDATE rr
   SET rr.Right_Values = ri.Right_Values
  FROM dbo.ST_RoleRight rr
  JOIN dbo.ST_RightInfo ri ON ri.Menu_ID = rr.Menu_ID
 WHERE rr.Role_No = 'Administrators'
   AND ri.Menu_ID BETWEEN 900201 AND 900210
   AND ISNULL(rr.Right_Values, '') <> ri.Right_Values;
INSERT INTO dbo.ST_RoleRight (Role_No, Menu_ID, Right_Values)
SELECT 'Administrators', ri.Menu_ID, ri.Right_Values
  FROM dbo.ST_RightInfo ri
 WHERE ri.Menu_ID BETWEEN 900201 AND 900210
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_RoleRight rr WHERE rr.Role_No = 'Administrators' AND rr.Menu_ID = ri.Menu_ID);
GO

/*---------- 21.15 配置项 ----------*/
/* 硬件通讯服务地址：留空即“只记任务不下发”（下发明细落 5 待人工），与日志维护模块同一口径 */
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Sync.Service.Url')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Sync.Service.Url', '', N'硬件通讯服务地址，留空时下发任务记为待人工（不阻断基础资料保存）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.Area.Label')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Consume.Area.Label', '食堂', N'XF_Area 的现场口径：单食堂项目填“食堂”，多楼层项目填“场所”');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.Dish.AreaMode')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Consume.Dish.AreaMode', '0', N'每日菜品是否按食堂隔离：0 通用（等同 CS）、1 按食堂（启用后建议停止在 CS 端维护每日菜品）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.Sync.RetryLimit')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Consume.Sync.RetryLimit', '3', N'下发失败自动重试上限，超过后不再自动重试');
GO

/*---------- 21.16 数据字典（下拉与状态文案，真实取值仍以数字为准） ----------*/
/* CS 基础表 ST_Dictionary.Table_Name 为 varchar(20)，下发状态字典键使用 19 字符的
   BM_CONSUME_SYNCSTAT，避免 21 字符的 BM_CONSUME_SYNCSTATUS 触发字符串截断 */
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
BEGIN
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_MODE' AND Dict_Id = '0')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_MODE', '消费模式', '0', '记次', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_MODE' AND Dict_Id = '1')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_MODE', '消费模式', '1', '记份', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_MODE' AND Dict_Id = '2')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_MODE', '消费模式', '2', '键值', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_MODE' AND Dict_Id = '3')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_MODE', '消费模式', '3', '金额', 1, 'BS消费基础资料');

    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_USETYPE' AND Dict_Id = '1')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_USETYPE', '消费机机型', '1', 'IC/ID 消费机', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_USETYPE' AND Dict_Id = '2')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_USETYPE', '消费机机型', '2', '人脸 F5501/F5502', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_USETYPE' AND Dict_Id = '3')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_USETYPE', '消费机机型', '3', '人脸 F5503/F5504', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_USETYPE' AND Dict_Id = '4')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_USETYPE', '消费机机型', '4', '人脸 F2201/F2202', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_USETYPE' AND Dict_Id = '5')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_USETYPE', '消费机机型', '5', '人脸 5506', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_USETYPE' AND Dict_Id = '6')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_USETYPE', '消费机机型', '6', '人脸 2203', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_USETYPE' AND Dict_Id = '7')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_USETYPE', '消费机机型', '7', '手持机 5589', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_USETYPE' AND Dict_Id = '8')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_USETYPE', '消费机机型', '8', '消费机 5550', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_USETYPE' AND Dict_Id = '9')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_USETYPE', '消费机机型', '9', '掌静脉 P5201/P5202', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_USETYPE' AND Dict_Id = '10')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_USETYPE', '消费机机型', '10', '掌静脉 5550P', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_USETYPE' AND Dict_Id = '11')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_USETYPE', '消费机机型', '11', '生物识别扩展机型', 1, 'BS消费基础资料');

    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_SYNCSTAT' AND Dict_Id = '0')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_SYNCSTAT', '下发状态', '0', '待下发', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_SYNCSTAT' AND Dict_Id = '1')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_SYNCSTAT', '下发状态', '1', '下发中', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_SYNCSTAT' AND Dict_Id = '2')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_SYNCSTAT', '下发状态', '2', '成功', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_SYNCSTAT' AND Dict_Id = '3')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_SYNCSTAT', '下发状态', '3', '失败', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_SYNCSTAT' AND Dict_Id = '4')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_SYNCSTAT', '下发状态', '4', '已取消', 1, 'BS消费基础资料');
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_CONSUME_SYNCSTAT' AND Dict_Id = '5')
        INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
        VALUES ('BM_CONSUME_SYNCSTAT', '下发状态', '5', '待人工', 1, 'BS消费基础资料');
END
GO

/*---------- 21.17 校验（执行后人工核对，不产生写入） ----------*/
-- SELECT Menu_ID, Menu_No, Menu_Name, Form_Name FROM dbo.ST_MenuInfo WHERE Menu_ID BETWEEN 900201 AND 900210;
-- SELECT COUNT(1) AS 权限码数 FROM dbo.BS_RightCodeMap WHERE Permission_Code LIKE 'consume:%';   -- 期望 41
-- SELECT COUNT(1) FROM dbo.XF_Section WHERE BS_Is_Enable IS NULL;                                -- 期望 0
-- SELECT COUNT(1) FROM dbo.SF_Repast  WHERE BS_Is_Enable IS NULL;                                -- 期望 0
-- SELECT COUNT(1) FROM dbo.XF_WareInfo WHERE BS_Is_Enable IS NULL;                               -- 期望 0
-- SELECT OBJECT_ID('dbo.BS_ChnToPY','FN'), dbo.BS_ChnToPY(N'红烧肉');                             -- 期望 HSR
-- SELECT name FROM sys.indexes WHERE name LIKE 'IX_BS_TS%' OR name LIKE 'IX_BS_BioLog%' OR name LIKE 'IX_BS_CBasicLog%';

/*---------- 21.18 数据治理（只读查询，清理动作由用户在页面执行） ----------*/
-- 1. 每日菜品重复排布（同食堂、同星期、同餐别、同菜品）
-- SELECT ISNULL(Area_No,'') AS Area_No, Ware_Week, Repast_No, Ware_ID, COUNT(*) AS Dup_Count, MIN(ID_KEY) AS Keep_Key
--   FROM dbo.XF_WareInWeek WHERE ISNULL(Repast_No,'') <> ''
--  GROUP BY ISNULL(Area_No,''), Ware_Week, Repast_No, Ware_ID HAVING COUNT(*) > 1;
-- 2. 非规范时间（小时位不足两位）
-- SELECT Repast_No, Bgn_Time, End_Time FROM dbo.SF_Repast WHERE LEN(Bgn_Time) <> 5 OR LEN(End_Time) <> 5;
-- 3. 非规范终端编号（长度不等于 6）
-- SELECT MOC_No, MOC_Name FROM dbo.ST_MOC WHERE LEN(MOC_No) <> 6;
-- 4. 类别用途与子系统不匹配（6.7 的异常标记，确认后由业务修正，不自动改写）
-- SELECT w.System_No, w.Ware_Type, t.Type_Mode, COUNT(*) AS Cnt
--   FROM dbo.XF_WareInfo w JOIN dbo.XF_WareType t ON t.Type_No = w.Ware_Type
--  WHERE (w.System_No = 'SF' AND t.Type_Mode <> 1) OR (w.System_No = 'XF' AND t.Type_Mode = 1)
--  GROUP BY w.System_No, w.Ware_Type, t.Type_Mode;

/*---------- 21.19 回退（危险，需先备份 8 张 BS_ 表与留痕数据） ----------*/
-- DROP VIEW  dbo.V_BS_AreaTree, dbo.V_BS_MocWithArea, dbo.V_BS_WareWithType;
-- DROP INDEX IX_BS_TSI_Status_Moc ON dbo.BS_TerminalSyncItem;  -- 其余索引同理
-- DROP FUNCTION dbo.BS_ChnToPY, dbo.BS_PyInitial;
-- DROP TABLE dbo.BS_BioSyncLog, dbo.BS_TerminalSyncItem, dbo.BS_TerminalSyncTask,
--            dbo.BS_ConsumeBasicLog, dbo.BS_MocModeExt, dbo.BS_MocExt, dbo.BS_WareExt, dbo.BS_AreaExt;
-- 新增列回退需先删默认约束，再 ALTER TABLE ... DROP COLUMN（16 处，见 14.10 清单）
-- DELETE FROM dbo.ST_MenuInfo WHERE Menu_ID BETWEEN 900201 AND 900210 AND System_No = 'BS';
GO

GO

/*==============================================================================
  第 22 节 消费管理 - 基础资料（文档 2026-12 修订版增量）
  本节的变更来自需求文档更新：
    1) 新增第十四章“端机状态”，需要端机作业明细表与状态采样列；
    2) 生物识别补齐 CS 可见的两个页签与十个动作，接口由 8 个扩到 20 个，
       批次动作码扩展到 5（注销特征）与 9（采集特征）；
    3) 终端机机型映射按 uMocSet.pas 第 125 行纠正（KQ_UseType 4 = 人脸 F5501/F5502）；
    4) 菜单与权限扩到 11 个叶子、47 个权限码；
    5) 数据字典统一到 BM_XF_ 前缀，并登记下发类型。
  全部脚本幂等，可重复执行；不含 DROP TABLE / TRUNCATE / 数据删除语句。
==============================================================================*/

/*---------- 22.1 端机作业明细表（BS_MaintJobItem） ----------*/
/* 端机状态页的四个写动作（下传参数、下传名单、收集脱机、提交缓存）都落 BS_MaintJob，
   逐台结果落本表。Status 沿用维护模块：0 待执行、1 执行中、2 成功、3 失败、4 取消。 */
IF OBJECT_ID(N'dbo.BS_MaintJobItem', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_MaintJobItem
    (
        Item_ID     bigint IDENTITY(1,1) NOT NULL,
        Job_ID      int          NOT NULL,
        MOC_No      varchar(6)   NOT NULL,
        Status      tinyint      NOT NULL CONSTRAINT DF_BS_MJI_Status DEFAULT (0),
        Message     nvarchar(500) NULL,
        Retry_Count smallint     NOT NULL CONSTRAINT DF_BS_MJI_Retry DEFAULT (0),
        Start_Time  datetime     NULL,
        Finish_Time datetime     NULL,
        CONSTRAINT PK_BS_MaintJobItem PRIMARY KEY CLUSTERED (Item_ID ASC),
        CONSTRAINT CK_BS_MJI_Status CHECK (Status IN (0,1,2,3,4))
    );
END
GO
/* 同一终端同一时刻只允许一个进行中的明细：由过滤唯一索引兜底，而不是靠应用层判断 */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_BS_MJI_BusyMoc' AND object_id = OBJECT_ID('dbo.BS_MaintJobItem'))
    CREATE UNIQUE INDEX UX_BS_MJI_BusyMoc ON dbo.BS_MaintJobItem (MOC_No) WHERE Status = 1;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_MJI_Job' AND object_id = OBJECT_ID('dbo.BS_MaintJobItem'))
    CREATE INDEX IX_BS_MJI_Job ON dbo.BS_MaintJobItem (Job_ID, Status);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_MJI_Moc' AND object_id = OBJECT_ID('dbo.BS_MaintJobItem'))
    CREATE INDEX IX_BS_MJI_Moc ON dbo.BS_MaintJobItem (MOC_No, Status) INCLUDE (Job_ID);
GO

/*---------- 22.2 新增列 ----------*/
/* 文档 14.4 用“Job_Type=31 + Sub_Type”表达端机动作与其子类型，但 BS_MaintJob.Job_Type 既有的取值是字符串
   （维护模块写 'backup'），改成数字会破坏既有查询与既有数据。折中：Job_Type 继续用 'mocstate' 表示大类，
   动作编号落到本列 Sub_Type（1 参数、2 名单、3 收集脱机、4 提交缓存），文档要求的区分度不缺。 */
IF COL_LENGTH('dbo.BS_MaintJob','Sub_Type') IS NULL
    ALTER TABLE dbo.BS_MaintJob ADD Sub_Type tinyint NULL;
GO

/* 端机状态采样时间：只被 BS 读取，CS 不感知；用于在列表上标注“状态已 N 天未更新” */
IF COL_LENGTH('dbo.BS_MocExt','Last_State_Time') IS NULL
    ALTER TABLE dbo.BS_MocExt ADD Last_State_Time datetime NULL;
GO

/* ST_MOC 的四个运行期列：不是本设计引入的语义，而是 CS 窗体启动时自行 ALTER 补齐的列。
   收进初始化脚本的目的是“BS 先于 CS 启动时不因缺列报错”；回退时不删除，删了 CS 端会读失败。 */
IF COL_LENGTH('dbo.ST_MOC','IsUpFinish') IS NULL
    ALTER TABLE dbo.ST_MOC ADD IsUpFinish bit NULL;
GO
IF COL_LENGTH('dbo.ST_MOC','IsUpSucc') IS NULL
    ALTER TABLE dbo.ST_MOC ADD IsUpSucc bit NULL;
GO
IF COL_LENGTH('dbo.ST_MOC','UpRecCount') IS NULL
    ALTER TABLE dbo.ST_MOC ADD UpRecCount int NULL;
GO
IF COL_LENGTH('dbo.ST_MOC','UpRecNo') IS NULL
    ALTER TABLE dbo.ST_MOC ADD UpRecNo int NULL;
GO

/*---------- 22.3 生物识别批次动作码放宽 ----------*/
/* 文档 15.9：Op_Type 取 1 上传人员、2 下载人员、3 删除终端人员、4 清空终端、5 注销特征、9 采集特征；
   6（下载考勤记录）、7（设置机号时间）、8（导入 U 盘）对应页签本期不实现，约束中不放开这三个值。
   先按名字找出旧约束再重建，避免不同现场约束名不一致导致脚本报错。 */
DECLARE @ckName sysname, @ckSql nvarchar(max);
/* 找“只允许 1–4 的 Op_Type 约束”：SQL Server 存的是 ([Op_Type]=(1) OR [Op_Type]=(2) ...)，
   因此按“引用 Op_Type 且未放开 5 与 9”识别，而不是按文本拼接匹配。 */
WHILE 1 = 1
BEGIN
    SELECT TOP 1 @ckName = dc.name
      FROM sys.check_constraints dc
     WHERE dc.parent_object_id = OBJECT_ID('dbo.BS_BioSyncLog')
       AND dc.definition LIKE '%Op_Type%'
       AND dc.definition NOT LIKE '%(5)%'
       AND dc.definition NOT LIKE '%(9)%';
    IF @ckName IS NULL BREAK;
    SET @ckSql = N'ALTER TABLE dbo.BS_BioSyncLog DROP CONSTRAINT ' + QUOTENAME(@ckName);
    EXEC sp_executesql @ckSql;
    SET @ckName = NULL;
END
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints
                WHERE parent_object_id = OBJECT_ID('dbo.BS_BioSyncLog') AND name = 'CK_BS_BioLog_OpType')
    ALTER TABLE dbo.BS_BioSyncLog WITH CHECK
        ADD CONSTRAINT CK_BS_BioLog_OpType CHECK (Op_Type IN (1,2,3,4,5,9));
GO

/*---------- 22.4 菜单：新增 900211 端机状态 ----------*/
/* 新文档 15.12 把端机状态挂在基础资料分组下（9003），CS 中该页属 SF_05 组，
   菜单归属作为 Q18 待确认；此处按文档默认值实现。 */
DECLARE @ConsumeGroup int = 9003;
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 900211)
INSERT INTO dbo.ST_MenuInfo
    (Menu_ID, System_No, Menu_No, Menu_Name, Menu_Hint, Para_ID, Call_Mode, Form_Name,
     ShortKey, Menu_Index, Image_Index, Separator, InToolBar, Remark)
VALUES (900211, 'BS', 'BS_XF_0111', N'端机状态', N'端机状态', @ConsumeGroup, 1, '/consume/terminal-state',
        NULL, 11, -1, 0, 0, N'在线监视、参数与名单下发、收集脱机记录、实时日志');
GO

/*---------- 22.5 权限码：41 → 47 ----------*/
/* 生物识别补齐四个动作（修改权限、采集、导出、导入），端机状态两个动作（查询、执行）。 */
DECLARE @NewRights TABLE (
    Menu_ID INT NOT NULL,
    Right_ID CHAR(1) NOT NULL,
    Right_Name NVARCHAR(20) NOT NULL,
    Permission_Code VARCHAR(64) NOT NULL
);
INSERT INTO @NewRights (Menu_ID, Right_ID, Right_Name, Permission_Code) VALUES
    (900210, '2', N'修改权限', 'consume:biometric:update'),
    (900211, '0', N'查看',     'consume:mocstate:view'),
    (900211, '1', N'执行',     'consume:mocstate:exec');

DECLARE @MenuId INT, @RightId CHAR(1), @RightName NVARCHAR(20), @Code VARCHAR(64), @MenuNo VARCHAR(20);
DECLARE right_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT Menu_ID, Right_ID, Right_Name, Permission_Code FROM @NewRights ORDER BY Menu_ID, Right_ID;
OPEN right_cursor;
FETCH NEXT FROM right_cursor INTO @MenuId, @RightId, @RightName, @Code;
WHILE @@FETCH_STATUS = 0
BEGIN
    SELECT @MenuNo = Menu_No FROM dbo.ST_MenuInfo WHERE Menu_ID = @MenuId;
    IF @MenuNo IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightValue WHERE Right_ID = @RightId AND Form_Name = @MenuNo)
            INSERT INTO dbo.ST_RightValue (Right_ID, Form_Name, Right_Name) VALUES (@RightId, @MenuNo, @RightName);
        IF NOT EXISTS (SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID = @MenuId AND Right_ID = @RightId)
            INSERT INTO dbo.BS_RightCodeMap (Menu_ID, Right_ID, Permission_Code, Api_Route, Remark)
            VALUES (@MenuId, @RightId, @Code, NULL, N'BS消费管理基础资料权限码');
    END
    FETCH NEXT FROM right_cursor INTO @MenuId, @RightId, @RightName, @Code;
END
CLOSE right_cursor;
DEALLOCATE right_cursor;

/* 权限位字符串按映射表重建，避免手写 '012345' 漏位 */
UPDATE ri
   SET ri.Right_Values = x.Rights
  FROM dbo.ST_RightInfo ri
  JOIN (SELECT m.Menu_ID,
               STUFF((SELECT '' + mm.Right_ID FROM dbo.BS_RightCodeMap mm
                       WHERE mm.Menu_ID = m.Menu_ID ORDER BY mm.Right_ID FOR XML PATH('')), 1, 0, '') AS Rights
          FROM dbo.BS_RightCodeMap m
         WHERE m.Menu_ID IN (900210, 900211)
         GROUP BY m.Menu_ID) x ON x.Menu_ID = ri.Menu_ID;

INSERT INTO dbo.ST_RightInfo (Menu_ID, Form_Name, Right_Values, Remark)
SELECT x.Menu_ID, m.Menu_No, x.Rights, N'BS消费管理基础资料权限位'
  FROM (SELECT m.Menu_ID,
               STUFF((SELECT '' + mm.Right_ID FROM dbo.BS_RightCodeMap mm
                       WHERE mm.Menu_ID = m.Menu_ID ORDER BY mm.Right_ID FOR XML PATH('')), 1, 0, '') AS Rights
          FROM dbo.BS_RightCodeMap m
         WHERE m.Menu_ID IN (900210, 900211)
         GROUP BY m.Menu_ID) x
  JOIN dbo.ST_MenuInfo m ON m.Menu_ID = x.Menu_ID
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_RightInfo ri WHERE ri.Menu_ID = x.Menu_ID);

/* 管理员角色默认补齐新权限位 */
UPDATE rr
   SET rr.Right_Values = ri.Right_Values
  FROM dbo.ST_RoleRight rr
  JOIN dbo.ST_RightInfo ri ON ri.Menu_ID = rr.Menu_ID
 WHERE rr.Role_No = 'Administrators'
   AND ri.Menu_ID IN (900210, 900211)
   AND ISNULL(rr.Right_Values, '') <> ri.Right_Values;

INSERT INTO dbo.ST_RoleRight (Role_No, Menu_ID, Right_Values)
SELECT 'Administrators', ri.Menu_ID, ri.Right_Values
  FROM dbo.ST_RightInfo ri
 WHERE ri.Menu_ID IN (900210, 900211)
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_RoleRight rr WHERE rr.Role_No = 'Administrators' AND rr.Menu_ID = ri.Menu_ID);
GO

/*---------- 22.6 数据字典统一到 BM_XF_ 前缀 + 机型纠正 ----------*/
/* 文档 15.13：BM_XF_CONSUMEMODE（消费模式）、BM_XF_MOCTYPE（终端机型）、BM_XF_SYNCTYPE（下发类型）。
   旧版用 BM_CONSUME_* 命名，本段先迁数据再清理旧键，避免前端下拉出现两套文案。 */
IF OBJECT_ID('dbo.ST_Dictionary', 'U') IS NOT NULL
BEGIN
    /* 消费模式 */
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
    SELECT v.Table_Name, v.Table_ChsName, v.Dict_Id, v.Dict_Value, 1, N'BS消费基础资料'
      FROM (VALUES
            ('BM_XF_CONSUMEMODE', N'消费模式', '0', N'记次'),
            ('BM_XF_CONSUMEMODE', N'消费模式', '1', N'记份'),
            ('BM_XF_CONSUMEMODE', N'消费模式', '2', N'键值'),
            ('BM_XF_CONSUMEMODE', N'消费模式', '3', N'金额')
           ) v(Table_Name, Table_ChsName, Dict_Id, Dict_Value)
     WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary d
                        WHERE d.Table_Name = v.Table_Name AND d.Dict_Id = v.Dict_Id);

    /* 终端机型：序号 1–11 与 KQ_UseType 一一对应（文档 11.4，源码确证） */
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
    SELECT v.Table_Name, v.Table_ChsName, v.Dict_Id, v.Dict_Value, 1, N'BS消费基础资料'
      FROM (VALUES
            ('BM_XF_MOCTYPE', N'终端机型', '1',  N'IC/ID'),
            ('BM_XF_MOCTYPE', N'终端机型', '2',  N'人脸 F5503'),
            ('BM_XF_MOCTYPE', N'终端机型', '3',  N'人脸 F5504'),
            ('BM_XF_MOCTYPE', N'终端机型', '4',  N'人脸 F5501/F5502'),
            ('BM_XF_MOCTYPE', N'终端机型', '5',  N'人脸 F2201/F2202'),
            ('BM_XF_MOCTYPE', N'终端机型', '6',  N'人脸 5506'),
            ('BM_XF_MOCTYPE', N'终端机型', '7',  N'人脸 2203'),
            ('BM_XF_MOCTYPE', N'终端机型', '8',  N'手持机 5589'),
            ('BM_XF_MOCTYPE', N'终端机型', '9',  N'5550'),
            ('BM_XF_MOCTYPE', N'终端机型', '10', N'掌静脉 P5201/P5202'),
            ('BM_XF_MOCTYPE', N'终端机型', '11', N'掌静脉 5550P')
           ) v(Table_Name, Table_ChsName, Dict_Id, Dict_Value)
     WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary d
                        WHERE d.Table_Name = v.Table_Name AND d.Dict_Id = v.Dict_Id);

    /* 下发类型：任务列表与作业详情用 */
    INSERT INTO dbo.ST_Dictionary (Table_Name, Table_ChsName, Dict_Id, Dict_Value, Is_SysCol, Remark)
    SELECT v.Table_Name, v.Table_ChsName, v.Dict_Id, v.Dict_Value, 1, N'BS消费基础资料'
      FROM (VALUES
            ('BM_XF_SYNCTYPE', N'下发类型', '1', N'终端参数'),
            ('BM_XF_SYNCTYPE', N'下发类型', '2', N'菜品与菜单'),
            ('BM_XF_SYNCTYPE', N'下发类型', '3', N'打折方案'),
            ('BM_XF_SYNCTYPE', N'下发类型', '4', N'键值')
           ) v(Table_Name, Table_ChsName, Dict_Id, Dict_Value)
     WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_Dictionary d
                        WHERE d.Table_Name = v.Table_Name AND d.Dict_Id = v.Dict_Id);

    /* 旧键清理：只删本模块自己写入的 BM_CONSUME_* （不触碰 CS 与其它模块的字典） */
    DELETE FROM dbo.ST_Dictionary
     WHERE Table_Name IN ('BM_CONSUME_MODE', 'BM_CONSUME_USETYPE', 'BM_CONSUME_SYNCSTATUS')
       AND Remark = N'BS消费基础资料';
END
GO

/*---------- 22.7 配置项 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'MocState.LogKeepMinutes')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('MocState.LogKeepMinutes', '15', N'端机状态实时日志保留分钟数（CS 固定约 14 分钟，此处可配）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'ISSHOWXFLOG')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('ISSHOWXFLOG', '0', N'端机状态-打开页面时是否自动展开实时消费日志');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.Service.Host')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Consume.Service.Host', '', N'消费服务地址覆盖，留空表示按 XF_Collect 启用记录取址（仅排查时临时填写）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.Service.Port')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Consume.Service.Port', '', N'消费服务端口覆盖，留空取 XF_Collect.Com_Port，再缺省 1868');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.ActionMap')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Consume.ActionMap', '', N'动作码映射覆盖（JSON），例如 {"DownloadPerson":{"action":9,"mode":0}}；留空用内置映射');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Biometric.FeatureService.Url')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Biometric.FeatureService.Url', '', N'人脸照片生成特征值的服务地址，留空时该功能明确拒绝执行');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Biometric.CaptureService.Url')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Biometric.CaptureService.Url', '', N'服务端采集代理地址（浏览器无法直连 USB 采集设备），留空时采集功能明确拒绝执行');
GO

/*---------- 22.8 视图（保持与文档 15.11 一致，不追加列） ----------*/
/* 端机状态页要的 Comm_Status / Comm_Content / Last_State_Time 由页面直接查 ST_MOC、BS_MocExt，
   不进这个只读视图：视图供区域汇总与 CS 侧只读引用，多列会与文档 15.11 的定义对不上，
   也会让既有 SELECT * 取到意外列。故本节只在视图缺失时按文档原样补建。 */
IF OBJECT_ID(N'dbo.V_BS_MocWithArea', N'V') IS NULL
EXEC(N'CREATE VIEW dbo.V_BS_MocWithArea AS
    SELECT m.MOC_No, m.MOC_Name, m.System_No, m.Area_No, a.Area_Name, s.Sect_No, s.Sect_Name,
           m.KQ_UseType, m.KQ_MocType, m.IP_Addr, m.Addr485, m.Consume_Mode, m.Key_Type,
           m.Discount_Kind, m.Download_Status, m.Download_Time,
           x.Is_Enabled, x.Online_Status, x.Last_Heartbeat, x.Fw_Version, x.Face_Count, x.Face_Capacity
      FROM dbo.ST_MOC m
      LEFT JOIN dbo.XF_Area a ON a.Area_No = m.Area_No
      LEFT JOIN dbo.XF_Section s ON s.Sect_No = a.Sect_No
      LEFT JOIN dbo.BS_MocExt x ON x.MOC_No = m.MOC_No');
GO

/*---------- 22.11 自愈：补齐 CS 已建终端缺失的 BS_MocExt 扩展行 ----------*/
-- 现象：端机状态-下传参数在 BS_MaintJobItem.Message 写
--       "该终端有进行中的下发作业，请等待完成后再试"，但库中并无进行中的作业。
-- 原因：Sync_Lock 的加锁语句是 UPDATE ... WHERE ISNULL(Sync_Lock,0)=0，
--       CS 新建的终端只有 ST_MOC 行、没有 BS_MocExt 行时，UPDATE 影响行数同样为 0，
--       被旧代码误判成"锁被占用"。这里幂等补行（Sync_Lock 默认 0），仅补缺失者，不动已有行。
-- 注意：代码侧 MocLock.Acquire 也会在加锁时按需补行；本节解决"存量终端首次下发前"的库状态。
IF OBJECT_ID(N'dbo.BS_MocExt', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.ST_MOC', N'U') IS NOT NULL
BEGIN
    INSERT INTO dbo.BS_MocExt (MOC_No, Is_Enabled, Online_Status, Sync_Policy, Sync_Lock, Update_User, Update_Time)
    SELECT m.MOC_No, 1, 0, 0, 0, 'SYSTEM', GETDATE()
      FROM dbo.ST_MOC m
     WHERE m.System_No = 'SF' AND ISNULL(m.MOC_Type, 'MOC') <> 'MDC'
       AND NOT EXISTS (SELECT 1 FROM dbo.BS_MocExt x WHERE x.MOC_No = m.MOC_No);
END
GO

/*---------- 22.9 校验（只读，执行后人工核对） ----------*/
-- 22.9.1 新增对象是否齐备：期望 1 个明细表、1 个视图、2 个 BS 新列（另 4 个是 ST_MOC 运行期列）、6 个新权限码、1 个新菜单
-- SELECT OBJECT_ID('dbo.BS_MaintJobItem','U') AS JobItemTable,
--        OBJECT_ID('dbo.V_BS_MocWithArea','V') AS MocView,
--        COL_LENGTH('dbo.BS_MocExt','Last_State_Time') AS LastStateTime,
--        COL_LENGTH('dbo.BS_MaintJob','Sub_Type') AS JobSubType,
--        COL_LENGTH('dbo.ST_MOC','IsUpFinish') AS IsUpFinish,
--        (SELECT COUNT(1) FROM dbo.BS_RightCodeMap WHERE Permission_Code LIKE 'consume:mocstate:%') AS MocStateRights,
--        (SELECT COUNT(1) FROM dbo.ST_MenuInfo WHERE Menu_ID = 900211) AS Menu900211;

-- 22.9.2 权限码总数应为 47
-- SELECT COUNT(1) AS ConsumeRights FROM dbo.BS_RightCodeMap WHERE Permission_Code LIKE 'consume:%';

-- 22.9.3 机型字典应严格等于 11 行且 4 为 F5501/F5502
-- SELECT Dict_Id, Dict_Value FROM dbo.ST_Dictionary WHERE Table_Name = 'BM_XF_MOCTYPE' ORDER BY CAST(Dict_Id AS INT);

-- 22.9.4 生物识别批次约束应放开到 5 与 9
-- SELECT name, definition FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('dbo.BS_BioSyncLog');

-- 22.9.5 端机作业明细的忙终端唯一索引应存在，且当前无重复
-- SELECT COUNT(1) AS BusyItems FROM dbo.BS_MaintJobItem WHERE Status = 1;

-- 22.9.6 ST_MOC 列数与 CS 4.2 脚本 + 4 个运行期列一致（防止把运行期补列误判为结构变更）
-- SELECT COUNT(1) AS MocColumns FROM sys.columns WHERE object_id = OBJECT_ID('dbo.ST_MOC');

/*---------- 22.10 回退（危险，需先备份） ----------*/
/*
-- 1) 菜单与权限（只删本节新增项）
-- DELETE FROM dbo.ST_RoleRight WHERE Menu_ID = 900211;
-- DELETE FROM dbo.ST_RightInfo  WHERE Menu_ID = 900211;
-- DELETE FROM dbo.BS_RightCodeMap WHERE Menu_ID IN (900210, 900211);
-- DELETE FROM dbo.ST_MenuInfo   WHERE Menu_ID = 900211 AND System_No = 'BS';
-- DELETE FROM dbo.ST_RightValue WHERE (Form_Name = 'BS_XF_0110' AND Right_ID IN ('2','3','4','5'))
--                                   OR (Form_Name = 'BS_XF_0111' AND Right_ID IN ('0','1'));
-- UPDATE dbo.ST_RightInfo SET Right_Values = '01' WHERE Menu_ID = 900210;
-- BS_RightCodeMap 的 900210 也会被上面的 IN (900210, 900211) 一并清掉，恢复权限位前先确认已回退前端

-- 2) 新增列（ST_MOC 的四个运行期列不删：删了 CS 端读取会失败）
-- ALTER TABLE dbo.BS_MocExt DROP COLUMN Last_State_Time;
-- ALTER TABLE dbo.BS_MaintJob DROP COLUMN Sub_Type;   -- 老数据无此列，删除不影响既有作业

-- 3) 视图与明细表
-- DROP VIEW dbo.V_BS_MocWithArea;
-- DROP TABLE dbo.BS_MaintJobItem;   -- 会丢失端机作业的逐台结果，先导出

-- 4) 字典回到旧键（仅在回退到旧版前端时需要）
-- DELETE FROM dbo.ST_Dictionary WHERE Table_Name IN ('BM_XF_CONSUMEMODE','BM_XF_MOCTYPE','BM_XF_SYNCTYPE') AND Remark = N'BS消费基础资料';

回退检查清单：
  a) ST_MenuInfo 中 900211 已不存在；
  b) BS_RightCodeMap 中 consume:mocstate:% 为 0 条，consume:biometric:% 回到 2 条；
  c) BS_MaintJobItem 已删除，BS_MaintJob 中 Job_Type='mocstate' 的历史作业不影响其它模块；
  d) CS 端能正常打开终端机状态（SF_0501）与生物识别消费机管理（SF_0107）两个窗体并保存、下发；
  e) BS 端终端机设置页仍能读出机型文案（回退字典前需确认前端已回退）。
*/

/*==============================================================================
  第 23 节 消费管理 - 业务处理（消费流水 / 消费纠错 / 手工补消费 / U 盘导入消费 / 异常与冲正）
  来源：《人脸通BS系统-消费管理-业务处理详细设计文档》2026-12-10 版
  本节变更：
    1) 新增 4 张 BS 表：BS_BizOpLog（动作留痕，文档 9.2）、BS_ImportBatch / BS_ImportItem（U 盘导入，
       文档 13.x）、BS_ReversalOrder（冲正单，文档 8.x）；
    2) XF_Consume 追加 3 个可空列（BS_Biz_Type / BS_Batch_No / BS_Op_User），XF_ConsumeDetail 追加
       BS_Row_Type：全部是 BS 自己写入的旁路列，不改 CS 既有列、不改既有语义，CS 端读写不受影响；
    3) 新增只读视图 V_BS_ConsumeFlow（文档 4.2），列与文档一致；
    4) 菜单 900221–900225（挂在新建的 9004 业务处理分组下）、13 个权限码、4 个参数；
    5) 索引：流水时间/批次、明细关联、留痕 trace、导入批次哈希、冲正单状态。
  全部脚本幂等，可重复执行；不含 DROP TABLE / TRUNCATE / 业务数据删除语句。
==============================================================================*/

/*---------- 23.1 业务动作留痕（BS_BizOpLog） ----------*/
/* 四个写动作（纠错/补录/导入/冲正）与两个只读动作（导出/异常处置）共用一张留痕表。
   (Trace_ID, Op_Type) 唯一：同一请求重复提交时靠它挡重复，调用方先查后写，撞索引即视为幂等命中。
   Op_Type：1 纠错、2 补录、3 导入、4 冲正、9 导出、10 异常处置、11 对账（文档 9.2）。 */
IF OBJECT_ID(N'dbo.BS_BizOpLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_BizOpLog
    (
        Log_ID        bigint IDENTITY(1,1) NOT NULL,
        Trace_ID      varchar(40)   NOT NULL,
        Op_Type       tinyint       NOT NULL,
        Target_Table  varchar(30)   NULL,
        Target_ID     bigint        NULL,
        Before_Json   nvarchar(max) NULL,
        After_Json    nvarchar(max) NULL,
        Fund_Delta    decimal(12,2) NULL,
        Balance_After decimal(12,2) NULL,
        Result        tinyint       NOT NULL CONSTRAINT DF_BS_BizOpLog_Result DEFAULT (1),
        Error_Code    varchar(20)   NULL,
        Error_Msg     nvarchar(500) NULL,
        Operator      varchar(20)   NULL,
        Op_Time       datetime      NOT NULL CONSTRAINT DF_BS_BizOpLog_Time DEFAULT (GETDATE()),
        Remark        nvarchar(200) NULL,
        CONSTRAINT PK_BS_BizOpLog PRIMARY KEY CLUSTERED (Log_ID ASC),
        CONSTRAINT CK_BS_BizOpLog_Result  CHECK (Result IN (0,1)),
        CONSTRAINT CK_BS_BizOpLog_OpType  CHECK (Op_Type IN (1,2,3,4,9,10,11))
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_BS_BizOpLog_Trace' AND object_id = OBJECT_ID('dbo.BS_BizOpLog'))
    CREATE UNIQUE INDEX UX_BS_BizOpLog_Trace ON dbo.BS_BizOpLog (Trace_ID, Op_Type);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_BizOpLog_Target' AND object_id = OBJECT_ID('dbo.BS_BizOpLog'))
    CREATE INDEX IX_BS_BizOpLog_Target ON dbo.BS_BizOpLog (Target_Table, Target_ID) INCLUDE (Trace_ID, Op_Type);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_BizOpLog_Time' AND object_id = OBJECT_ID('dbo.BS_BizOpLog'))
    CREATE INDEX IX_BS_BizOpLog_Time ON dbo.BS_BizOpLog (Op_Time DESC);
GO
/* 唯一索引与“同一次请求里对多笔流水各纠一次”冲突时，代码侧按 2601/2627 静默处理（留痕不阻断主业务），
   幂等回放只认首个成功行，故这里不改索引口径。 */

/*---------- 23.2 U 盘导入批次（BS_ImportBatch） ----------*/
/* Status：0 待解析、1 解析中、2 待确认、3 执行中、4 已完成、5 失败、6 已取消/已回滚（文档 13.4）。
   File_Hash 用于“同一文件已成功导入”的拦截，File_Path 指向 App_Data/import/yyyyMM 下的副本。 */
IF OBJECT_ID(N'dbo.BS_ImportBatch', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_ImportBatch
    (
        Batch_No    varchar(20)   NOT NULL,
        File_Name   nvarchar(200) NULL,
        File_Hash   char(64)      NULL,
        File_Path   nvarchar(300) NULL,
        MOC_No      varchar(6)    NULL,
        Row_Total   int           NOT NULL CONSTRAINT DF_BS_ImportBatch_Total   DEFAULT (0),
        Row_Success int           NOT NULL CONSTRAINT DF_BS_ImportBatch_Success DEFAULT (0),
        Row_Fail    int           NOT NULL CONSTRAINT DF_BS_ImportBatch_Fail    DEFAULT (0),
        Row_Skip    int           NOT NULL CONSTRAINT DF_BS_ImportBatch_Skip    DEFAULT (0),
        Status      tinyint       NOT NULL CONSTRAINT DF_BS_ImportBatch_Status  DEFAULT (0),
        Operator    varchar(20)   NULL,
        Start_Time  datetime      NOT NULL CONSTRAINT DF_BS_ImportBatch_Start   DEFAULT (GETDATE()),
        End_Time    datetime      NULL,
        Error_Msg   nvarchar(500) NULL,
        Remark      nvarchar(200) NULL,
        CONSTRAINT PK_BS_ImportBatch PRIMARY KEY CLUSTERED (Batch_No ASC),
        CONSTRAINT CK_BS_ImportBatch_Status CHECK (Status IN (0,1,2,3,4,5,6))
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ImportBatch_Hash' AND object_id = OBJECT_ID('dbo.BS_ImportBatch'))
    CREATE INDEX IX_BS_ImportBatch_Hash ON dbo.BS_ImportBatch (File_Hash, Status);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ImportBatch_Time' AND object_id = OBJECT_ID('dbo.BS_ImportBatch'))
    CREATE INDEX IX_BS_ImportBatch_Time ON dbo.BS_ImportBatch (Start_Time DESC);
GO

/*---------- 23.3 U 盘导入明细（BS_ImportItem） ----------*/
/* 一行源文件一条记录：解析结果（Person_ID / Consume_Time / Fund / Mode / Data_Type）先落这里，
   确认入库时逐条写业务表并回填 Result 与 Target_ID。
   Result：0 待入库、1 已入库、2 跳过、3 错误。 */
IF OBJECT_ID(N'dbo.BS_ImportItem', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_ImportItem
    (
        Item_ID      bigint IDENTITY(1,1) NOT NULL,
        Batch_No     varchar(20)   NOT NULL,
        Line_No      int           NOT NULL,
        Raw_Text     nvarchar(400) NULL,
        Card_No      varchar(12)   NULL,
        Person_ID    int           NULL,
        Consume_Time datetime      NULL,
        Fund         decimal(12,2) NULL,
        Mode         tinyint       NULL,
        Data_Type    tinyint       NULL,
        Result       tinyint       NOT NULL CONSTRAINT DF_BS_ImportItem_Result DEFAULT (0),
        Reason       nvarchar(200) NULL,
        Target_Table varchar(30)   NULL,
        Target_ID    bigint        NULL,
        CONSTRAINT PK_BS_ImportItem PRIMARY KEY CLUSTERED (Item_ID ASC),
        CONSTRAINT CK_BS_ImportItem_Result CHECK (Result IN (0,1,2,3))
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ImportItem_Batch' AND object_id = OBJECT_ID('dbo.BS_ImportItem'))
    CREATE INDEX IX_BS_ImportItem_Batch ON dbo.BS_ImportItem (Batch_No, Result) INCLUDE (Line_No);
/* 同一批次内行号唯一：重复解析先 DELETE 再写，异常中断也能靠它兜住半截数据 */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_BS_ImportItem_Line' AND object_id = OBJECT_ID('dbo.BS_ImportItem'))
    CREATE UNIQUE INDEX UX_BS_ImportItem_Line ON dbo.BS_ImportItem (Batch_No, Line_No);
GO

/*---------- 23.4 冲正单（BS_ReversalOrder） ----------*/
/* Status：0 待审、1 已通过、2 已执行、3 已驳回、4 已撤销（文档 8.6）。
   Reason_Type：1 金额错误、2 重复扣款、3 终端错刷、4 跨期更正、9 其他。
   任何金额都必须他人审批（Apply_User <> Approve_User），阈值以上审批意见必填。 */
IF OBJECT_ID(N'dbo.BS_ReversalOrder', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_ReversalOrder
    (
        Reversal_No    varchar(20)   NOT NULL,
        Source_Table   varchar(30)   NOT NULL CONSTRAINT DF_BS_ReversalOrder_Src DEFAULT ('XF_Consume'),
        Source_ID      bigint        NOT NULL,
        Person_ID      int           NOT NULL,
        Fund           decimal(12,2) NOT NULL,
        Reason_Type    tinyint       NOT NULL CONSTRAINT DF_BS_ReversalOrder_RType DEFAULT (9),
        Reason         nvarchar(200) NULL,
        Status         tinyint       NOT NULL CONSTRAINT DF_BS_ReversalOrder_Status DEFAULT (0),
        Apply_User     varchar(20)   NULL,
        Apply_Time     datetime      NOT NULL CONSTRAINT DF_BS_ReversalOrder_ATime DEFAULT (GETDATE()),
        Approve_User   varchar(20)   NULL,
        Approve_Time   datetime      NULL,
        Approve_Remark nvarchar(200) NULL,
        Execute_Time   datetime      NULL,
        Exec_ID        bigint        NULL,
        Trace_ID       varchar(40)   NULL,
        CONSTRAINT PK_BS_ReversalOrder PRIMARY KEY CLUSTERED (Reversal_No ASC),
        CONSTRAINT CK_BS_ReversalOrder_Status CHECK (Status IN (0,1,2,3,4)),
        CONSTRAINT CK_BS_ReversalOrder_RType  CHECK (Reason_Type IN (1,2,3,4,9)),
        CONSTRAINT CK_BS_ReversalOrder_Fund   CHECK (Fund > 0)
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ReversalOrder_Status' AND object_id = OBJECT_ID('dbo.BS_ReversalOrder'))
    CREATE INDEX IX_BS_ReversalOrder_Status ON dbo.BS_ReversalOrder (Status, Apply_Time DESC);
/* 同一来源流水只允许存在一张在途冲正单（0 待审 / 1 已通过），避免两张单各自扣一次。
   过滤唯一索引的谓词不支持 OR/IN，这里用普通索引 + 应用层校验（V0803）兜住，
   索引列顺序保证“按来源查在途单”是单次 seek。 */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_ReversalOrder_Source' AND object_id = OBJECT_ID('dbo.BS_ReversalOrder'))
    CREATE INDEX IX_BS_ReversalOrder_Source ON dbo.BS_ReversalOrder (Source_Table, Source_ID, Status);
GO

/*---------- 23.5 XF_Consume / XF_ConsumeDetail 追加列（只增不删） ----------*/
/* 三条不写规则（文档 2.4）：不写终端原始流水、不改历史 Data_Type、不物理删除。
   BS 的四个写动作全部以“新增一条记录 + 旁路列标注来源”实现，故只需 4 个可空列。 */
IF COL_LENGTH('dbo.XF_Consume','BS_Biz_Type') IS NULL
    ALTER TABLE dbo.XF_Consume ADD BS_Biz_Type tinyint NULL;
GO
IF COL_LENGTH('dbo.XF_Consume','BS_Batch_No') IS NULL
    ALTER TABLE dbo.XF_Consume ADD BS_Batch_No varchar(20) NULL;
GO
IF COL_LENGTH('dbo.XF_Consume','BS_Op_User') IS NULL
    ALTER TABLE dbo.XF_Consume ADD BS_Op_User varchar(20) NULL;
GO
IF COL_LENGTH('dbo.XF_ConsumeDetail','BS_Row_Type') IS NULL
    ALTER TABLE dbo.XF_ConsumeDetail ADD BS_Row_Type tinyint NULL;
GO
/* BS_Biz_Type：1 纠错冲销、2 补录、3 导入、4 冲正，NULL 表示终端写入（历史数据全部为 NULL，语义即“终端写入”）。
   BS_Row_Type：1 终端明细、2 BS 补录明细。两者都不参与 CS 报表口径。 */

/*---------- 23.6 流水侧索引 ----------*/
/* 流水页按时间倒序翻页，纠错/冲正按人员回溯，导入回滚按批次号定位。 */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_XF_Consume_Time_Person' AND object_id = OBJECT_ID('dbo.XF_Consume'))
    CREATE INDEX IX_XF_Consume_Time_Person ON dbo.XF_Consume (Consume_Time DESC, Person_ID) INCLUDE (Consume_Fund, Data_Type);
/* 2026-12-14：IX_XF_Consume_Batch 原为筛选索引（WHERE BS_Batch_No IS NOT NULL）。
   CS 遗留过程 XF_pd_UploadConsumeCache 以 QUOTED_IDENTIFIER=OFF 创建，过程内
   INSERT INTO XF_Consume 命中筛选索引时报 1934（SET 选项 QUOTED_IDENTIFIER 不正确）。
   调用会话 SET ON 对过程无效（过程按创建时捕获的 SET 执行），故改为普通索引。 */
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_XF_Consume_Batch' AND object_id = OBJECT_ID('dbo.XF_Consume') AND filter_definition IS NOT NULL)
    DROP INDEX IX_XF_Consume_Batch ON dbo.XF_Consume;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_XF_Consume_Batch' AND object_id = OBJECT_ID('dbo.XF_Consume'))
    CREATE INDEX IX_XF_Consume_Batch ON dbo.XF_Consume (BS_Batch_No);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_XF_ConsumeDetail_Order' AND object_id = OBJECT_ID('dbo.XF_ConsumeDetail'))
    CREATE INDEX IX_XF_ConsumeDetail_Order ON dbo.XF_ConsumeDetail (order_no, person_id);
GO

/*---------- 23.7 只读视图 V_BS_ConsumeFlow（文档 4.2） ----------*/
/* 列与文档一致，不追加列：明细单独查 XF_ConsumeDetail（按 order_no = COM_No 或 'BS:'+ID_KEY 关联）。
   视图缺失时才建，已存在不重建，避免覆盖现场对视图的授权。 */
IF OBJECT_ID(N'dbo.V_BS_ConsumeFlow', N'V') IS NULL
EXEC(N'CREATE VIEW dbo.V_BS_ConsumeFlow AS
    SELECT c.ID_KEY AS ID_KEY, c.Person_ID AS Person_ID, p.Person_No AS Person_No, p.Person_Name AS Person_Name,
           p.Dept_ID AS Dept_ID, d.Dept_Name AS Dept_Name, c.System_No AS System_No, c.Consume_Mode AS Consume_Mode,
           c.Consume_Time AS Consume_Time, c.Consume_Fund AS Consume_Fund, c.Before_Fund AS Before_Fund,
           c.Consume_Copy AS Consume_Copy, c.Consume_TimeLen AS Consume_TimeLen, c.Consume_Capacity AS Consume_Capacity,
           c.Repast_No AS Repast_No, r.Repast_Name AS Repast_Name, c.Ware_ID AS Ware_ID, w.Ware_Name AS Ware_Name,
           c.MOC_No AS MOC_No, m.MOC_Name AS MOC_Name, c.COM_No AS COM_No, c.Card_Balance AS Card_Balance,
           c.DB_Balance AS DB_Balance, c.Card_SmallAccount AS Card_SmallAccount, ISNULL(c.Data_Type, 0) AS Data_Type,
           c.Remark AS Remark, c.Download_Time AS Download_Time, c.OrderID AS OrderID, c.BarCode AS BarCode,
           c.BS_Biz_Type AS BS_Biz_Type, c.BS_Batch_No AS BS_Batch_No, c.BS_Op_User AS BS_Op_User
      FROM dbo.XF_Consume c
      LEFT JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID
      LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
      LEFT JOIN dbo.SF_Repast r ON r.Repast_No = c.Repast_No
      LEFT JOIN dbo.XF_WareInfo w ON w.Ware_ID = c.Ware_ID
      LEFT JOIN dbo.ST_MOC m ON m.MOC_No = c.MOC_No');
GO

/*---------- 23.8 菜单：9004 业务处理分组 + 900221–900225 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 9004)
    INSERT INTO dbo.ST_MenuInfo
        (Menu_ID, System_No, Menu_No, Menu_Name, Menu_Hint, Para_ID, Call_Mode, Form_Name,
         ShortKey, Menu_Index, Image_Index, Separator, InToolBar, Remark)
    VALUES (9004, 'BS', 'BS_XF_02', N'业务处理', N'业务处理', 9002, 1, NULL, NULL, 2, -1, 0, 0, NULL);
GO
/* Form_Name 存前端路由，与 21.13 / 22.4 的既有约定一致 */
DECLARE @BizPages TABLE (
    Menu_ID INT NOT NULL,
    Menu_No VARCHAR(20) NOT NULL,
    Menu_Name NVARCHAR(20) NOT NULL,
    Form_Name VARCHAR(50) NOT NULL,
    Menu_Index TINYINT NOT NULL
);
INSERT INTO @BizPages (Menu_ID, Menu_No, Menu_Name, Form_Name, Menu_Index) VALUES
    (900221, 'BS_XF_0201', N'消费流水',       '/consume/records',    1),
    (900222, 'BS_XF_0202', N'消费纠错',       '/consume/correction', 2),
    (900223, 'BS_XF_0203', N'手工补消费',     '/consume/manual',     3),
    (900224, 'BS_XF_0204', N'U盘导入消费',    '/consume/import',     4),
    (900225, 'BS_XF_0205', N'异常与冲正',     '/consume/reversal',   5);
INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Menu_Hint, Para_ID, Call_Mode, Form_Name,
                             ShortKey, Menu_Index, Image_Index, Separator, InToolBar, Remark)
SELECT p.Menu_ID, 'BS', p.Menu_No, p.Menu_Name, p.Menu_Name, 9004, 1, p.Form_Name, NULL, p.Menu_Index, -1, 0, 0, NULL
  FROM @BizPages p
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo m WHERE m.Menu_ID = p.Menu_ID);
GO

/*---------- 23.9 权限码：13 个动作 ----------*/
/* 流水 2（查看/导出）、纠错 3（查看/纠错/导出）、补录 2（查看/补消费）、
   导入 3（查看/导入/导出）、冲正 3（查看/申请/审批）。审批与申请同表不同码，实现“他人审批”。 */
DECLARE @BizRights TABLE (
    Menu_ID INT NOT NULL,
    Right_ID CHAR(1) NOT NULL,
    Right_Name NVARCHAR(20) NOT NULL,
    Permission_Code VARCHAR(64) NOT NULL
);
INSERT INTO @BizRights (Menu_ID, Right_ID, Right_Name, Permission_Code) VALUES
    (900221, '0', N'查看',       'consume:record:view'),
    (900221, '1', N'导出',       'consume:record:export'),
    (900222, '0', N'查看',       'consume:correction:view'),
    (900222, '1', N'纠错',       'consume:correction:create'),
    (900222, '2', N'导出',       'consume:correction:export'),
    (900223, '0', N'查看',       'consume:manual:view'),
    (900223, '1', N'补消费',     'consume:manual:create'),
    (900224, '0', N'查看',       'consume:import:view'),
    (900224, '1', N'导入',       'consume:import:create'),
    (900224, '2', N'导出',       'consume:import:export'),
    (900225, '0', N'查看',       'consume:reversal:view'),
    (900225, '1', N'冲正申请',   'consume:reversal:create'),
    (900225, '2', N'冲正审批',   'consume:reversal:approve');

DECLARE @MenuId INT, @RightId CHAR(1), @RightName NVARCHAR(20), @Code VARCHAR(64), @MenuNo VARCHAR(20);
DECLARE right_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT Menu_ID, Right_ID, Right_Name, Permission_Code FROM @BizRights ORDER BY Menu_ID, Right_ID;
OPEN right_cursor;
FETCH NEXT FROM right_cursor INTO @MenuId, @RightId, @RightName, @Code;
WHILE @@FETCH_STATUS = 0
BEGIN
    SELECT @MenuNo = Menu_No FROM dbo.ST_MenuInfo WHERE Menu_ID = @MenuId;
    IF @MenuNo IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightValue WHERE Right_ID = @RightId AND Form_Name = @MenuNo)
            INSERT INTO dbo.ST_RightValue (Right_ID, Form_Name, Right_Name) VALUES (@RightId, @MenuNo, @RightName);
        IF NOT EXISTS (SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID = @MenuId AND Right_ID = @RightId)
            INSERT INTO dbo.BS_RightCodeMap (Menu_ID, Right_ID, Permission_Code, Api_Route, Remark)
            VALUES (@MenuId, @RightId, @Code, NULL, N'BS消费管理业务处理权限码');
    END
    FETCH NEXT FROM right_cursor INTO @MenuId, @RightId, @RightName, @Code;
END
CLOSE right_cursor;
DEALLOCATE right_cursor;

/* 权限位字符串按映射表重建（与 21.14 / 22.5 同一写法），避免手写漏位 */
UPDATE ri
   SET ri.Right_Values = x.Rights
  FROM dbo.ST_RightInfo ri
  JOIN (SELECT m.Menu_ID,
               STUFF((SELECT '' + mm.Right_ID FROM dbo.BS_RightCodeMap mm
                       WHERE mm.Menu_ID = m.Menu_ID ORDER BY mm.Right_ID FOR XML PATH('')), 1, 0, '') AS Rights
          FROM dbo.BS_RightCodeMap m
         WHERE m.Menu_ID BETWEEN 900221 AND 900225
         GROUP BY m.Menu_ID) x ON x.Menu_ID = ri.Menu_ID;

INSERT INTO dbo.ST_RightInfo (Menu_ID, Form_Name, Right_Values, Remark)
SELECT x.Menu_ID, m.Menu_No, x.Rights, N'BS消费管理业务处理权限位'
  FROM (SELECT m.Menu_ID,
               STUFF((SELECT '' + mm.Right_ID FROM dbo.BS_RightCodeMap mm
                       WHERE mm.Menu_ID = m.Menu_ID ORDER BY mm.Right_ID FOR XML PATH('')), 1, 0, '') AS Rights
          FROM dbo.BS_RightCodeMap m
         WHERE m.Menu_ID BETWEEN 900221 AND 900225
         GROUP BY m.Menu_ID) x
  JOIN dbo.ST_MenuInfo m ON m.Menu_ID = x.Menu_ID
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_RightInfo ri WHERE ri.Menu_ID = x.Menu_ID);

UPDATE rr
   SET rr.Right_Values = ri.Right_Values
  FROM dbo.ST_RoleRight rr
  JOIN dbo.ST_RightInfo ri ON ri.Menu_ID = rr.Menu_ID
 WHERE rr.Role_No = 'Administrators'
   AND ri.Menu_ID BETWEEN 900221 AND 900225
   AND ISNULL(rr.Right_Values, '') <> ri.Right_Values;

INSERT INTO dbo.ST_RoleRight (Role_No, Menu_ID, Right_Values)
SELECT 'Administrators', ri.Menu_ID, ri.Right_Values
  FROM dbo.ST_RightInfo ri
 WHERE ri.Menu_ID BETWEEN 900221 AND 900225
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_RoleRight rr WHERE rr.Role_No = 'Administrators' AND rr.Menu_ID = ri.Menu_ID);
GO

/*---------- 23.10 参数（BS_SysConfig） ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.Reversal.ApproveThreshold')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Consume.Reversal.ApproveThreshold', '500', N'冲正审批阈值（元）：达到或超过时审批意见必填；任何金额都必须他人审批');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.Except.FundThreshold')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Consume.Except.FundThreshold', '100', N'异常清单“超额”判定阈值（元），另叠加该机 Limit_Fund');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.Import.MaxRows')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Consume.Import.MaxRows', '50000', N'单次 U 盘导入的最大行数，超出请拆分文件');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.Manual.SeparateRow')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Consume.Manual.SeparateRow', '1', N'手工补消费是否强制写一条明细（1 是，保证主记录金额=明细之和）');
IF NOT EXISTS (SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key = 'Consume.Import.AllowDuplicate')
    INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark)
    VALUES ('Consume.Import.AllowDuplicate', '0', N'是否允许重复导入同一文件（按 SHA256 判定，0 拦截）');
GO

/*---------- 23.11 自愈：历史流水的旁路列保持 NULL ----------*/
/* 历史 XF_Consume 行的 BS_Biz_Type 全为 NULL，代码把 NULL 解释为“终端写入”，不需要回填；
   本节只把“导入成功但批次状态停在 3（执行中）”的历史批次收尾，避免页面永远显示执行中。 */
IF OBJECT_ID(N'dbo.BS_ImportBatch', N'U') IS NOT NULL
BEGIN
    UPDATE b
       SET b.Status = 5,
           b.End_Time = ISNULL(b.End_Time, GETDATE()),
           b.Error_Msg = ISNULL(b.Error_Msg, N'服务重启时批次仍为执行中，已标记失败，请重新上传')
      FROM dbo.BS_ImportBatch b
     WHERE b.Status = 3
       AND ISNULL(b.Start_Time, GETDATE()) < DATEADD(HOUR, -2, GETDATE());
END
GO

/*---------- 23.12 校验（只读，执行后人工核对） ----------*/
-- 23.12.1 新增对象是否齐备：期望 4 表全非空、2 个视图/列检查非空
-- SELECT OBJECT_ID('dbo.BS_BizOpLog','U') AS BizOpLog, OBJECT_ID('dbo.BS_ImportBatch','U') AS ImportBatch,
--        OBJECT_ID('dbo.BS_ImportItem','U') AS ImportItem, OBJECT_ID('dbo.BS_ReversalOrder','U') AS ReversalOrder,
--        OBJECT_ID('dbo.V_BS_ConsumeFlow','V') AS ConsumeFlowView,
--        COL_LENGTH('dbo.XF_Consume','BS_Biz_Type') AS BizType, COL_LENGTH('dbo.XF_Consume','BS_Batch_No') AS BatchNo,
--        COL_LENGTH('dbo.XF_Consume','BS_Op_User') AS OpUser, COL_LENGTH('dbo.XF_ConsumeDetail','BS_Row_Type') AS RowType;

-- 23.12.2 4 个可空列应为 NULL 且无默认约束（有默认值会污染 CS 端插入的语义）
-- SELECT c.name, c.is_nullable, dc.name AS DefaultConstraint
--   FROM sys.columns c LEFT JOIN sys.default_constraints dc ON dc.object_id = c.object_id AND dc.parent_column_id = c.column_id
--  WHERE c.object_id = OBJECT_ID('dbo.XF_Consume') AND c.name LIKE 'BS[_]%';

-- 23.12.3 菜单与权限：期望 5 个叶子菜单、13 条权限码
-- SELECT COUNT(1) AS Menus FROM dbo.ST_MenuInfo WHERE Menu_ID BETWEEN 900221 AND 900225 AND System_No = 'BS';
-- SELECT COUNT(1) AS Rights FROM dbo.BS_RightCodeMap
--  WHERE Permission_Code IN ('consume:record:view','consume:record:export','consume:correction:view',
--        'consume:correction:create','consume:correction:export','consume:manual:view','consume:manual:create',
--        'consume:import:view','consume:import:create','consume:import:export','consume:reversal:view',
--        'consume:reversal:create','consume:reversal:approve');

-- 23.12.4 权限位应与映射表一致（逐菜单比对，结果集为空才正确）
-- SELECT m.Menu_ID, m.Rights AS FromMap, ri.Right_Values AS InRightInfo
--   FROM (SELECT Menu_ID,
--                STUFF((SELECT '' + Right_ID FROM dbo.BS_RightCodeMap mm
--                        WHERE mm.Menu_ID = x.Menu_ID ORDER BY Right_ID FOR XML PATH('')),1,0,'') AS Rights
--           FROM dbo.BS_RightCodeMap x WHERE x.Menu_ID BETWEEN 900221 AND 900225 GROUP BY Menu_ID) m
--   LEFT JOIN dbo.ST_RightInfo ri ON ri.Menu_ID = m.Menu_ID
--  WHERE ISNULL(ri.Right_Values,'') <> m.Rights;

-- 23.12.5 在途冲正单不应重复（同来源流水最多 1 张）
-- SELECT Source_Table, Source_ID, COUNT(1) AS Cnt FROM dbo.BS_ReversalOrder
--  WHERE Status IN (0,1) GROUP BY Source_Table, Source_ID HAVING COUNT(1) > 1;

-- 23.12.6 视图列序应与文档 4.2 一致（30 列）
-- SELECT COUNT(1) AS ViewColumns FROM sys.columns WHERE object_id = OBJECT_ID('dbo.V_BS_ConsumeFlow');

/*---------- 23.13 回退（危险，需先备份 BS_BizOpLog / BS_ImportBatch / BS_ImportItem / BS_ReversalOrder） ----------*/
/*
-- 1) 菜单与权限（只删本节新增项）
-- DELETE FROM dbo.ST_RoleRight WHERE Menu_ID BETWEEN 900221 AND 900225 AND Role_No = 'Administrators';
-- DELETE FROM dbo.ST_RightInfo  WHERE Menu_ID BETWEEN 900221 AND 900225;
-- DELETE FROM dbo.BS_RightCodeMap WHERE Menu_ID BETWEEN 900221 AND 900225;
-- DELETE FROM dbo.ST_RightValue WHERE Form_Name IN ('BS_XF_0201','BS_XF_0202','BS_XF_0203','BS_XF_0204','BS_XF_0205');
-- DELETE FROM dbo.ST_MenuInfo   WHERE Menu_ID BETWEEN 900221 AND 900225 AND System_No = 'BS';
-- DELETE FROM dbo.ST_MenuInfo   WHERE Menu_ID = 9004 AND System_No = 'BS';

-- 2) 参数
-- DELETE FROM dbo.BS_SysConfig WHERE Config_Key IN ('Consume.Reversal.ApproveThreshold','Consume.Except.FundThreshold',
--        'Consume.Import.MaxRows','Consume.Manual.SeparateRow','Consume.Import.AllowDuplicate');

-- 3) 视图与索引
-- DROP VIEW  dbo.V_BS_ConsumeFlow;
-- DROP INDEX IX_XF_Consume_Time_Person ON dbo.XF_Consume;
-- DROP INDEX IX_XF_Consume_Batch       ON dbo.XF_Consume;
-- DROP INDEX IX_XF_ConsumeDetail_Order ON dbo.XF_ConsumeDetail;

-- 4) 新增列（前提：BS 写入的流水已按 23.12 导出留档；删列会丢掉“哪条是纠错/补录/导入/冲正”的标注）
-- ALTER TABLE dbo.XF_Consume       DROP COLUMN BS_Biz_Type, BS_Batch_No, BS_Op_User;
-- ALTER TABLE dbo.XF_ConsumeDetail DROP COLUMN BS_Row_Type;

-- 5) 4 张 BS 表（先确认数据已导出）
-- DROP TABLE dbo.BS_ReversalOrder, dbo.BS_ImportItem, dbo.BS_ImportBatch, dbo.BS_BizOpLog;

回退检查清单：
  a) ST_MenuInfo 中 900221–900225 与 9004 均已不存在；
  b) BS_RightCodeMap 中 consume:record:% / consume:correction:% / consume:manual:% / consume:import:% /
     consume:reversal:% 均为 0 条，consume: 前缀总数回到 47 条；
  c) XF_Consume 无 BS_ 前缀列后，CS 端消费流水窗体（SF_0301）能正常打开与导出；
  d) 新前端已回退（否则 5 个页面会因缺接口报 404，菜单也不可见）；
  e) ST_Card 余额已与服务端对账一致（回退不会自动冲回已执行的正负流水，需先按留痕表核对）。
*/

/*==============================================================================
  第 24 节  余额校准与挂账（卡务中心-资金业务）
  - 新增 BS_BalanceAdjustOrder（校准单）、BS_BalanceArrears（挂账）两张表
  - 新增菜单 910307「余额校准」与权限码 card:adjust:view/create/approve
  - 复核规则：普通账号须双人复核（提交人≠复核人）；Admin（账号 Admin 或角色 Administrators）为最高权限，可同时作为提交人和复核人
  - 并发控制：同一人员同时只允许一张待复核/待执行校准单；执行时若存在更新校准单或库内快照已变化则拒绝，避免旧单覆盖新余额
  - 脚本幂等，可重复执行；不使用计算列/筛选索引以外的特性，兼容 SQL Server 2008 R2
==============================================================================*/
IF OBJECT_ID('dbo.BS_BalanceAdjustOrder', 'U') IS NULL
    CREATE TABLE dbo.BS_BalanceAdjustOrder (
        ID_KEY         BIGINT IDENTITY(1,1) NOT NULL,
        Person_ID      INT           NOT NULL,
        Card_No        VARCHAR(12)   NULL,
        Basis          VARCHAR(20)   NOT NULL CONSTRAINT DF_BS_BAOrder_Basis DEFAULT ('CARD_BALANCE'),
        Card_Read      MONEY         NULL,
        Card_Balance   MONEY         NULL,
        Write_Balance  MONEY         NULL,
        Arrears_Fund   MONEY         NULL CONSTRAINT DF_BS_BAOrder_Arrears DEFAULT (0),
        Reason         VARCHAR(100)  NULL,
        Status         TINYINT       NOT NULL CONSTRAINT DF_BS_BAOrder_Status DEFAULT (0), -- 0待审 1通过 2已执行 3驳回
        Apply_User     VARCHAR(20)   NOT NULL,
        Apply_Time     DATETIME      NOT NULL CONSTRAINT DF_BS_BAOrder_ApplyTime DEFAULT (GETDATE()),
        Approve_User   VARCHAR(20)   NULL,
        Approve_Time   DATETIME      NULL,
        Approve_Remark VARCHAR(200)  NULL,
        Execute_Time   DATETIME      NULL,
        Exec_Log_ID    BIGINT        NULL,
        Arrears_ID     BIGINT        NULL,
        Request_No     VARCHAR(40)   NULL,
        CONSTRAINT PK_BS_BalanceAdjustOrder PRIMARY KEY CLUSTERED (ID_KEY ASC)
    );
GO
IF OBJECT_ID('dbo.BS_BalanceAdjustOrder', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_BAOrder_Request' AND object_id = OBJECT_ID('dbo.BS_BalanceAdjustOrder'))
    CREATE UNIQUE INDEX IX_BS_BAOrder_Request ON dbo.BS_BalanceAdjustOrder (Request_No) WHERE Request_No IS NOT NULL;
GO
IF OBJECT_ID('dbo.BS_BalanceArrears', 'U') IS NULL
    CREATE TABLE dbo.BS_BalanceArrears (
        ID_KEY          BIGINT IDENTITY(1,1) NOT NULL,
        Person_ID       INT           NOT NULL,
        Card_No         VARCHAR(12)   NULL,
        Arrears_Fund    MONEY         NOT NULL,
        Settled_Fund    MONEY         NOT NULL CONSTRAINT DF_BS_Arrears_Settled DEFAULT (0),
        Balance_Fund    MONEY         NOT NULL,
        Status          TINYINT       NOT NULL CONSTRAINT DF_BS_Arrears_Status DEFAULT (0), -- 0未结清 1已结清
        Source_Balance  MONEY         NULL,
        Written_Balance MONEY         NULL,
        Adjust_Log_ID   BIGINT        NULL,
        Reason          VARCHAR(20)   NULL,
        Remark          VARCHAR(200)  NULL,
        Op_User         VARCHAR(20)   NOT NULL,
        Op_Time         DATETIME      NOT NULL CONSTRAINT DF_BS_Arrears_OpTime DEFAULT (GETDATE()),
        Client_IP       VARCHAR(50)   NULL,
        Settle_Time     DATETIME      NULL,
        CONSTRAINT PK_BS_BalanceArrears PRIMARY KEY CLUSTERED (ID_KEY ASC)
    );
GO
IF OBJECT_ID('dbo.BS_BalanceArrears', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BS_Arrears_Person' AND object_id = OBJECT_ID('dbo.BS_BalanceArrears'))
    CREATE INDEX IX_BS_Arrears_Person ON dbo.BS_BalanceArrears (Person_ID ASC, Status ASC);
GO
/* 24.1 菜单 */
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 910307)
    INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Para_ID, Call_Mode, Form_Name, Menu_Index)
    VALUES (910307, 'BS', 'BS_CARD_BALADJ', N'余额校准', 9001, 1, '/card/balance-adjust', 7);
GO
/* 24.2 权限位与权限码 */
DECLARE @AdjRights TABLE (Right_ID CHAR(1), Right_Name NVARCHAR(20), Code VARCHAR(64), Sort TINYINT);
INSERT INTO @AdjRights (Right_ID, Right_Name, Code, Sort) VALUES
    ('0', N'查看', 'card:adjust:view', 1),
    ('1', N'校准', 'card:adjust:create', 2),
    ('2', N'复核', 'card:adjust:approve', 3);
DECLARE @AdjRightId CHAR(1), @AdjRightName NVARCHAR(20), @AdjCode VARCHAR(64);
DECLARE adj_right_cursor CURSOR LOCAL FAST_FORWARD FOR SELECT Right_ID, Right_Name, Code FROM @AdjRights ORDER BY Sort;
OPEN adj_right_cursor;
FETCH NEXT FROM adj_right_cursor INTO @AdjRightId, @AdjRightName, @AdjCode;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightValue WHERE Right_ID = @AdjRightId AND Form_Name = 'BS_CARD_BALADJ')
        INSERT INTO dbo.ST_RightValue (Right_ID, Form_Name, Right_Name) VALUES (@AdjRightId, 'BS_CARD_BALADJ', @AdjRightName);
    IF NOT EXISTS (SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID = 910307 AND Right_ID = @AdjRightId)
        INSERT INTO dbo.BS_RightCodeMap (Menu_ID, Right_ID, Permission_Code, Api_Route, Remark)
        VALUES (910307, @AdjRightId, @AdjCode, NULL, N'BS余额校准权限码');
    FETCH NEXT FROM adj_right_cursor INTO @AdjRightId, @AdjRightName, @AdjCode;
END
CLOSE adj_right_cursor;
DEALLOCATE adj_right_cursor;
GO
IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID = 910307)
    INSERT INTO dbo.ST_RightInfo (Menu_ID, Form_Name, Right_Values, Remark)
    VALUES (910307, 'BS_CARD_BALADJ', '012', N'BS余额校准权限位');
GO
/* 24.3 管理员授权 */
INSERT INTO dbo.ST_RoleRight (Role_No, Menu_ID, Right_Values)
SELECT 'Administrators', 910307, '012'
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_RoleRight WHERE Role_No = 'Administrators' AND Menu_ID = 910307);
GO

/*==============================================================================
 25. 消费管理 - 明细报表与汇总报表（只读报表；导出复用 BS_ReportJob）
   需求文档：
     人脸通BS系统-消费管理-明细报表详细设计文档.docx（5 页：900231–900235）
     人脸通BS系统-消费管理-汇总报表详细设计文档.docx（6 页：900241–900246）
   本节目录：
     25.1 查询索引（2 条）
     25.2 菜单（分组 9005 / 9006 + 11 个叶子）
     25.3 权限位与权限码（15 个权限码 / 33 条映射）
     25.4 权限位重建与管理员授权
     25.5 自愈：超时未收尾的导出任务
     25.6 校验（只读）
     25.7 回退（危险）
   约束：不新建业务表、不改任何 CS 表结构、不删任何对象。汇总页不落派生视图，
         后端用 OBJECT_ID('dbo.XF_ConsumeHistory','U') 判断后自行 UNION ALL，
         缺历史表的现场自动退化为只统计 XF_Consume。
   字典：需求文档 9.4 / 10.4 的字典键（consume.dataType 等）仓库未建 BS_Dict 表，
         按文档回退约定由前端常量文件（src/pages/consume/shared.tsx）维护。
==============================================================================*/

/*---------- 25.1 查询索引（明细报表文档 9.2） ----------*/
/* 与 23.6 同理，一律普通索引：CS 遗留过程以 QUOTED_IDENTIFIER=OFF 写 XF_Consume，筛选索引会报 1934。 */
IF OBJECT_ID(N'dbo.XF_Consume', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_XF_Consume_Repast_Time' AND object_id = OBJECT_ID('dbo.XF_Consume'))
    CREATE INDEX IX_XF_Consume_Repast_Time ON dbo.XF_Consume (Repast_No, Consume_Time)
        INCLUDE (Person_ID, MOC_No, Consume_Fund, Data_Type);
GO
IF OBJECT_ID(N'dbo.XF_PayRecord', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_XF_PayRecord_Time_State' AND object_id = OBJECT_ID('dbo.XF_PayRecord'))
    CREATE INDEX IX_XF_PayRecord_Time_State ON dbo.XF_PayRecord (Consume_Time, Pay_state)
        INCLUDE (Person_id, Consume_Fund, Moc_No, OrderID);
GO

/*---------- 25.2 菜单：9005 明细报表 / 9006 汇总报表 + 11 个叶子 ----------*/
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 9005)
    INSERT INTO dbo.ST_MenuInfo
        (Menu_ID, System_No, Menu_No, Menu_Name, Menu_Hint, Para_ID, Call_Mode, Form_Name,
         ShortKey, Menu_Index, Image_Index, Separator, InToolBar, Remark)
    VALUES (9005, 'BS', 'BS_XF_03', N'明细报表', N'明细报表', 9002, 1, NULL, NULL, 3, -1, 0, 0, NULL);
GO
IF NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID = 9006)
    INSERT INTO dbo.ST_MenuInfo
        (Menu_ID, System_No, Menu_No, Menu_Name, Menu_Hint, Para_ID, Call_Mode, Form_Name,
         ShortKey, Menu_Index, Image_Index, Separator, InToolBar, Remark)
    VALUES (9006, 'BS', 'BS_XF_04', N'汇总报表', N'汇总报表', 9002, 1, NULL, NULL, 4, -1, 0, 0, NULL);
GO
/* Form_Name 存前端路由（与 23.8 约定一致）；Menu_No 取文档 9.3 / 10.3 的 BS_XF_0231.. / BS_XF_0241.. */
DECLARE @RptPages TABLE (
    Menu_ID INT NOT NULL,
    Menu_No VARCHAR(20) NOT NULL,
    Menu_Name NVARCHAR(20) NOT NULL,
    Form_Name VARCHAR(50) NOT NULL,
    Para_ID INT NOT NULL,
    Menu_Index TINYINT NOT NULL
);
INSERT INTO @RptPages (Menu_ID, Menu_No, Menu_Name, Form_Name, Para_ID, Menu_Index) VALUES
    (900231, 'BS_XF_0231', N'正常消费明细表',       '/consume/report/normal',      9005, 1),
    (900232, 'BS_XF_0232', N'纠错与补消费明细表',   '/consume/report/correction',  9005, 2),
    (900233, 'BS_XF_0233', N'异常消费记录明细表',   '/consume/report/abnormal',    9005, 3),
    (900234, 'BS_XF_0234', N'时长消费明细表',       '/consume/report/time',        9005, 4),
    (900235, 'BS_XF_0235', N'二维码支付日志',       '/consume/report/qrcode-log',  9005, 5),
    (900241, 'BS_XF_0241', N'部门餐别汇总表',       '/consume/summary/dept',       9006, 1),
    (900242, 'BS_XF_0242', N'人员餐别汇总表',       '/consume/summary/person',     9006, 2),
    (900243, 'BS_XF_0243', N'餐别日报表',           '/consume/summary/repast',     9006, 3),
    (900244, 'BS_XF_0244', N'机台餐别汇总表',       '/consume/summary/moc',        9006, 4),
    (900245, 'BS_XF_0245', N'品种消费汇总表',       '/consume/summary/ware',       9006, 5),
    (900246, 'BS_XF_0246', N'二维码消费汇总',       '/consume/summary/qrcode',     9006, 6);
INSERT INTO dbo.ST_MenuInfo (Menu_ID, System_No, Menu_No, Menu_Name, Menu_Hint, Para_ID, Call_Mode, Form_Name,
                             ShortKey, Menu_Index, Image_Index, Separator, InToolBar, Remark)
SELECT p.Menu_ID, 'BS', p.Menu_No, p.Menu_Name, p.Menu_Name, p.Para_ID, 1, p.Form_Name, NULL, p.Menu_Index, -1, 0, 0, NULL
  FROM @RptPages p
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_MenuInfo m WHERE m.Menu_ID = p.Menu_ID);
GO

/*---------- 25.3 权限位与权限码 ----------*/
/* 每个页面 3 位：0 查看（页内权限码）、1 导出（五页/六页共用码）、2 下钻/钻取（共用码）。
   明细 5 页共用 consume:report:export / consume:report:drive；汇总 6 页共用 consume:summary:export / consume:summary:drill。
   与后端 [RequirePermission] / [BsRequire] 上的权限码逐一对应：
     明细：normal / correction / abnormal / time / qrcodeLog + export + drive
     汇总：dept / person / repast / moc / ware / qrcode + export + drill
   共 15 个权限码、33 条映射（5×3 + 6×3）。 */
DECLARE @RptRights TABLE (
    Menu_ID INT NOT NULL,
    Right_ID CHAR(1) NOT NULL,
    Right_Name NVARCHAR(20) NOT NULL,
    Permission_Code VARCHAR(64) NOT NULL
);
INSERT INTO @RptRights (Menu_ID, Right_ID, Right_Name, Permission_Code) VALUES
    (900231, '0', N'查看', 'consume:report:normal'),
    (900231, '1', N'导出', 'consume:report:export'),
    (900231, '2', N'下钻', 'consume:report:drive'),
    (900232, '0', N'查看', 'consume:report:correction'),
    (900232, '1', N'导出', 'consume:report:export'),
    (900232, '2', N'下钻', 'consume:report:drive'),
    (900233, '0', N'查看', 'consume:report:abnormal'),
    (900233, '1', N'导出', 'consume:report:export'),
    (900233, '2', N'下钻', 'consume:report:drive'),
    (900234, '0', N'查看', 'consume:report:time'),
    (900234, '1', N'导出', 'consume:report:export'),
    (900234, '2', N'下钻', 'consume:report:drive'),
    (900235, '0', N'查看', 'consume:report:qrcodeLog'),
    (900235, '1', N'导出', 'consume:report:export'),
    (900235, '2', N'下钻', 'consume:report:drive'),
    (900241, '0', N'查看', 'consume:summary:dept'),
    (900241, '1', N'导出', 'consume:summary:export'),
    (900241, '2', N'钻取', 'consume:summary:drill'),
    (900242, '0', N'查看', 'consume:summary:person'),
    (900242, '1', N'导出', 'consume:summary:export'),
    (900242, '2', N'钻取', 'consume:summary:drill'),
    (900243, '0', N'查看', 'consume:summary:repast'),
    (900243, '1', N'导出', 'consume:summary:export'),
    (900243, '2', N'钻取', 'consume:summary:drill'),
    (900244, '0', N'查看', 'consume:summary:moc'),
    (900244, '1', N'导出', 'consume:summary:export'),
    (900244, '2', N'钻取', 'consume:summary:drill'),
    (900245, '0', N'查看', 'consume:summary:ware'),
    (900245, '1', N'导出', 'consume:summary:export'),
    (900245, '2', N'钻取', 'consume:summary:drill'),
    (900246, '0', N'查看', 'consume:summary:qrcode'),
    (900246, '1', N'导出', 'consume:summary:export'),
    (900246, '2', N'钻取', 'consume:summary:drill');

DECLARE @MenuId INT, @RightId CHAR(1), @RightName NVARCHAR(20), @Code VARCHAR(64), @MenuNo VARCHAR(20);
DECLARE rpt_right_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT Menu_ID, Right_ID, Right_Name, Permission_Code FROM @RptRights ORDER BY Menu_ID, Right_ID;
OPEN rpt_right_cursor;
FETCH NEXT FROM rpt_right_cursor INTO @MenuId, @RightId, @RightName, @Code;
WHILE @@FETCH_STATUS = 0
BEGIN
    SELECT @MenuNo = Menu_No FROM dbo.ST_MenuInfo WHERE Menu_ID = @MenuId;
    IF @MenuNo IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.ST_RightValue WHERE Right_ID = @RightId AND Form_Name = @MenuNo)
            INSERT INTO dbo.ST_RightValue (Right_ID, Form_Name, Right_Name) VALUES (@RightId, @MenuNo, @RightName);
        IF NOT EXISTS (SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID = @MenuId AND Right_ID = @RightId)
            INSERT INTO dbo.BS_RightCodeMap (Menu_ID, Right_ID, Permission_Code, Api_Route, Remark)
            VALUES (@MenuId, @RightId, @Code, NULL, N'BS消费管理报表权限码');
    END
    FETCH NEXT FROM rpt_right_cursor INTO @MenuId, @RightId, @RightName, @Code;
END
CLOSE rpt_right_cursor;
DEALLOCATE rpt_right_cursor;
GO

/*---------- 25.4 权限位重建与管理员授权 ----------*/
/* 与 21.14 / 23.9 同一写法：Right_Values 由映射表推导，避免手写漏位 */
UPDATE ri
   SET ri.Right_Values = x.Rights
  FROM dbo.ST_RightInfo ri
  JOIN (SELECT m.Menu_ID,
               STUFF((SELECT '' + mm.Right_ID FROM dbo.BS_RightCodeMap mm
                       WHERE mm.Menu_ID = m.Menu_ID ORDER BY mm.Right_ID FOR XML PATH('')), 1, 0, '') AS Rights
          FROM dbo.BS_RightCodeMap m
         WHERE (m.Menu_ID BETWEEN 900231 AND 900235 OR m.Menu_ID BETWEEN 900241 AND 900246)
         GROUP BY m.Menu_ID) x ON x.Menu_ID = ri.Menu_ID;

INSERT INTO dbo.ST_RightInfo (Menu_ID, Form_Name, Right_Values, Remark)
SELECT x.Menu_ID, m.Menu_No, x.Rights, N'BS消费管理报表权限位'
  FROM (SELECT m.Menu_ID,
               STUFF((SELECT '' + mm.Right_ID FROM dbo.BS_RightCodeMap mm
                       WHERE mm.Menu_ID = m.Menu_ID ORDER BY mm.Right_ID FOR XML PATH('')), 1, 0, '') AS Rights
          FROM dbo.BS_RightCodeMap m
         WHERE (m.Menu_ID BETWEEN 900231 AND 900235 OR m.Menu_ID BETWEEN 900241 AND 900246)
         GROUP BY m.Menu_ID) x
  JOIN dbo.ST_MenuInfo m ON m.Menu_ID = x.Menu_ID
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_RightInfo ri WHERE ri.Menu_ID = x.Menu_ID);

UPDATE rr
   SET rr.Right_Values = ri.Right_Values
  FROM dbo.ST_RoleRight rr
  JOIN dbo.ST_RightInfo ri ON ri.Menu_ID = rr.Menu_ID
 WHERE rr.Role_No = 'Administrators'
   AND (ri.Menu_ID BETWEEN 900231 AND 900235 OR ri.Menu_ID BETWEEN 900241 AND 900246)
   AND ISNULL(rr.Right_Values, '') <> ri.Right_Values;

INSERT INTO dbo.ST_RoleRight (Role_No, Menu_ID, Right_Values)
SELECT 'Administrators', ri.Menu_ID, ri.Right_Values
  FROM dbo.ST_RightInfo ri
 WHERE (ri.Menu_ID BETWEEN 900231 AND 900235 OR ri.Menu_ID BETWEEN 900241 AND 900246)
   AND NOT EXISTS (SELECT 1 FROM dbo.ST_RoleRight rr WHERE rr.Role_No = 'Administrators' AND rr.Menu_ID = ri.Menu_ID);
GO

/*---------- 25.5 自愈：超时未收尾的导出任务 ----------*/
/* 导出任务在进程内排队列，服务重启会丢失未完成任务；把创建超过 2 小时仍停在 0/1 的任务收尾为失败，
   避免任务查询页一直转圈。成功任务的过期文件由下载接口按 Expire_Time 拒绝访问，Wb 不在此删除磁盘文件。 */
IF OBJECT_ID(N'dbo.BS_ReportJob', N'U') IS NOT NULL
BEGIN
    UPDATE dbo.BS_ReportJob
       SET Status = 3,
           Error_Msg = ISNULL(Error_Msg, N'服务重启时任务未完成，请重新导出'),
           Finish_Time = ISNULL(Finish_Time, GETDATE())
     WHERE Status IN (0, 1)
       AND Create_Time < DATEADD(HOUR, -2, GETDATE());
END
GO

/*---------- 25.6 校验（只读，执行后人工核对） ----------*/
-- 25.6.1 菜单与分组：期望 2 个分组 + 11 个叶子，全部 System_No='BS'
-- SELECT COUNT(1) AS Groups FROM dbo.ST_MenuInfo WHERE Menu_ID IN (9005, 9006) AND System_No = 'BS';
-- SELECT COUNT(1) AS Pages FROM dbo.ST_MenuInfo WHERE (Menu_ID BETWEEN 900231 AND 900235 OR Menu_ID BETWEEN 900241 AND 900246) AND System_No = 'BS';

-- 25.6.2 页面路由与菜单名（应看到 11 行，Form_Name 均为 /consume/report/* 或 /consume/summary/*）
-- SELECT Menu_ID, Menu_No, Menu_Name, Form_Name, Para_ID, Menu_Index
--   FROM dbo.ST_MenuInfo
--  WHERE Menu_ID BETWEEN 900231 AND 900235 OR Menu_ID BETWEEN 900241 AND 900246
--  ORDER BY Menu_ID;

-- 25.6.3 权限码：期望 33 条映射、15 个去重权限码
-- SELECT COUNT(1) AS Mappings, COUNT(DISTINCT Permission_Code) AS Codes
--   FROM dbo.BS_RightCodeMap
--  WHERE Menu_ID BETWEEN 900231 AND 900235 OR Menu_ID BETWEEN 900241 AND 900246;

-- 25.6.4 权限位应与映射表一致（结果集为空才正确）
-- SELECT m.Menu_ID, m.Rights AS FromMap, ri.Right_Values AS InRightInfo
--   FROM (SELECT Menu_ID,
--                STUFF((SELECT '' + Right_ID FROM dbo.BS_RightCodeMap mm
--                        WHERE mm.Menu_ID = x.Menu_ID ORDER BY Right_ID FOR XML PATH('')), 1, 0, '') AS Rights
--           FROM dbo.BS_RightCodeMap x
--          WHERE x.Menu_ID BETWEEN 900231 AND 900235 OR x.Menu_ID BETWEEN 900241 AND 900246
--          GROUP BY Menu_ID) m
--   LEFT JOIN dbo.ST_RightInfo ri ON ri.Menu_ID = m.Menu_ID
--  WHERE ISNULL(ri.Right_Values, '') <> m.Rights;

-- 25.6.5 管理员授权：期望 11 行、Right_Values 均为 '012'
-- SELECT COUNT(1) AS AdminRows FROM dbo.ST_RoleRight
--  WHERE Role_No = 'Administrators'
--    AND (Menu_ID BETWEEN 900231 AND 900235 OR Menu_ID BETWEEN 900241 AND 900246);

-- 25.6.6 权限名称：期望 33 行，按 (Right_ID, Form_Name) 能取到“查看/导出/下钻/钻取”
-- SELECT r.Form_Name, r.Right_ID, r.Right_Name
--   FROM dbo.ST_RightValue r
--  WHERE r.Form_Name LIKE 'BS_XF_023%' OR r.Form_Name LIKE 'BS_XF_024%'
--  ORDER BY r.Form_Name, r.Right_ID;

-- 25.6.7 索引：期望 2 条都是普通索引（filter_definition IS NULL）
-- SELECT name, filter_definition FROM sys.indexes
--  WHERE name IN ('IX_XF_Consume_Repast_Time', 'IX_XF_PayRecord_Time_State');

-- 25.6.8 导出任务表就绪（复用卡务中心，不新建）：期望 1
-- SELECT COUNT(1) AS JobTableReady FROM sys.tables WHERE name = 'BS_ReportJob';

/*---------- 25.7 回退（危险，需先备份并先下线 11 个页面） ----------*/
/*
-- 1) 菜单与权限（只删本节新增项）
-- DELETE FROM dbo.ST_RoleRight WHERE Menu_ID BETWEEN 900231 AND 900235 AND Role_No = 'Administrators';
-- DELETE FROM dbo.ST_RoleRight WHERE Menu_ID BETWEEN 900241 AND 900246 AND Role_No = 'Administrators';
-- DELETE FROM dbo.ST_RightInfo  WHERE Menu_ID BETWEEN 900231 AND 900235;
-- DELETE FROM dbo.ST_RightInfo  WHERE Menu_ID BETWEEN 900241 AND 900246;
-- DELETE FROM dbo.BS_RightCodeMap WHERE Menu_ID BETWEEN 900231 AND 900235;
-- DELETE FROM dbo.BS_RightCodeMap WHERE Menu_ID BETWEEN 900241 AND 900246;
-- DELETE FROM dbo.ST_RightValue WHERE Form_Name IN ('BS_XF_0231','BS_XF_0232','BS_XF_0233','BS_XF_0234','BS_XF_0235',
--                                                    'BS_XF_0241','BS_XF_0242','BS_XF_0243','BS_XF_0244','BS_XF_0245','BS_XF_0246');
-- DELETE FROM dbo.ST_MenuInfo   WHERE (Menu_ID BETWEEN 900231 AND 900235 OR Menu_ID BETWEEN 900241 AND 900246) AND System_No = 'BS';
-- DELETE FROM dbo.ST_MenuInfo   WHERE Menu_ID IN (9005, 9006) AND System_No = 'BS';

-- 2) 索引（纯查询索引，删除不影响业务与 CS）
-- IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_XF_Consume_Repast_Time' AND object_id = OBJECT_ID('dbo.XF_Consume'))
--     DROP INDEX IX_XF_Consume_Repast_Time ON dbo.XF_Consume;
-- IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_XF_PayRecord_Time_State' AND object_id = OBJECT_ID('dbo.XF_PayRecord'))
--     DROP INDEX IX_XF_PayRecord_Time_State ON dbo.XF_PayRecord;

-- 3) 导出临时文件（手工清理，路径 <站点>/App_Data/report_export/）
--    只删已过期任务（Expire_Time < GETDATE()）对应的文件，未过期文件先让用户下载完再删。

回退检查清单：
  a) ST_MenuInfo 中 900231–900235、900241–900246 与 9005/9006 均已不存在；
  b) BS_RightCodeMap 中 Menu_ID 落在上述 11 个菜单的映射为 0 条；
  c) 其他域权限码条数不变（consume:record:% / consume:correction:% / … 等业务处理码未被波及）；
  d) 两条报表索引已不存在，XF_Consume / XF_PayRecord 仍可正常写入（CS 端消费、支付链路不受影响）；
  e) 三个前端已同步回退（否则页面会因缺接口 404，菜单也不可见）；
  f) BS_ReportJob 与卡务中心共用，不得随本节回退删除。
*/

/* ============================================================================
   26. 考勤管理-基础设置（只增不删；均可重复执行）
   覆盖：账套操作审计、规则参数元数据、年度法定假、人员变更日志、排班作业；
         4 个可空/带默认值列、5 个索引；34 项参数元数据；9100 段菜单与 34 个权限码映射。
   说明：本节不改名/不删除任何 CS 既有对象，回退只需停用页面并忽略 BS_ 新增对象。
   ============================================================================ */

IF OBJECT_ID(N'dbo.BS_KqAccountOp', N'U') IS NULL
CREATE TABLE dbo.BS_KqAccountOp(
    ID_KEY bigint IDENTITY(1,1) NOT NULL,
    Account_Code varchar(10) NOT NULL,
    Op_Type tinyint NOT NULL,
    Step smallint NOT NULL CONSTRAINT DF_BS_KqAccountOp_Step DEFAULT(0),
    Table_Name varchar(40) NULL,
    Row_Count int NULL,
    Result tinyint NOT NULL,
    Operator varchar(20) NULL,
    Op_Time datetime NOT NULL CONSTRAINT DF_BS_KqAccountOp_Time DEFAULT(GETDATE()),
    Message varchar(400) NULL,
    CONSTRAINT PK_BS_KqAccountOp PRIMARY KEY CLUSTERED (ID_KEY)
);
GO
IF OBJECT_ID(N'dbo.BS_KqParamMeta', N'U') IS NULL
CREATE TABLE dbo.BS_KqParamMeta(
    Param_Code varchar(20) NOT NULL,
    Display_Name varchar(40) NOT NULL,
    Param_Group varchar(20) NOT NULL,
    Value_Type tinyint NOT NULL CONSTRAINT DF_BS_KqParamMeta_Type DEFAULT(1),
    Min_Value int NULL,
    Max_Value int NULL,
    Options varchar(200) NULL,
    Default_Value varchar(100) NULL,
    Is_Visible bit NOT NULL CONSTRAINT DF_BS_KqParamMeta_Vis DEFAULT(1),
    Is_Readonly bit NOT NULL CONSTRAINT DF_BS_KqParamMeta_Ro DEFAULT(0),
    Sort_No smallint NOT NULL CONSTRAINT DF_BS_KqParamMeta_Sort DEFAULT(0),
    Help_Text varchar(400) NULL,
    CONSTRAINT PK_BS_KqParamMeta PRIMARY KEY CLUSTERED (Param_Code)
);
GO
IF OBJECT_ID(N'dbo.BS_KqHolidayYear', N'U') IS NULL
CREATE TABLE dbo.BS_KqHolidayYear(
    ID_KEY int IDENTITY(1,1) NOT NULL,
    Holiday_Year smallint NOT NULL,
    Holiday_Date varchar(10) NOT NULL,
    Holiday_Name varchar(30) NOT NULL,
    Day_Type tinyint NOT NULL CONSTRAINT DF_BS_KqHolidayYear_Type DEFAULT(0),
    Source tinyint NOT NULL CONSTRAINT DF_BS_KqHolidayYear_Src DEFAULT(2),
    Remark varchar(100) NULL,
    User_No varchar(20) NULL,
    Update_Date datetime NULL CONSTRAINT DF_BS_KqHolidayYear_Date DEFAULT(GETDATE()),
    CONSTRAINT PK_BS_KqHolidayYear PRIMARY KEY CLUSTERED (ID_KEY)
);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='UX_BS_KqHolidayYear' AND object_id=OBJECT_ID(N'dbo.BS_KqHolidayYear'))
CREATE UNIQUE INDEX UX_BS_KqHolidayYear ON dbo.BS_KqHolidayYear(Holiday_Year, Holiday_Date);
GO
IF OBJECT_ID(N'dbo.BS_KqPersonLog', N'U') IS NULL
CREATE TABLE dbo.BS_KqPersonLog(
    ID_KEY bigint IDENTITY(1,1) NOT NULL,
    Person_ID int NOT NULL,
    Change_Type tinyint NOT NULL,
    Field_List varchar(200) NULL,
    Old_Value varchar(400) NULL,
    New_Value varchar(400) NULL,
    Operator varchar(20) NULL,
    Op_Time datetime NOT NULL CONSTRAINT DF_BS_KqPersonLog_Time DEFAULT(GETDATE()),
    Remark varchar(200) NULL,
    CONSTRAINT PK_BS_KqPersonLog PRIMARY KEY CLUSTERED (ID_KEY)
);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqPersonLog_Person' AND object_id=OBJECT_ID(N'dbo.BS_KqPersonLog'))
CREATE INDEX IX_BS_KqPersonLog_Person ON dbo.BS_KqPersonLog(Person_ID, Op_Time DESC);
GO
IF OBJECT_ID(N'dbo.BS_KqScheduleJob', N'U') IS NULL
CREATE TABLE dbo.BS_KqScheduleJob(
    Job_ID bigint IDENTITY(1,1) NOT NULL,
    Job_Type tinyint NOT NULL,
    Account_Code varchar(10) NOT NULL,
    Start_Date varchar(10) NULL,
    Class_No varchar(6) NULL,
    Scope_Desc varchar(200) NULL,
    Total int NOT NULL CONSTRAINT DF_BS_KqScheduleJob_Total DEFAULT(0),
    Done int NOT NULL CONSTRAINT DF_BS_KqScheduleJob_Done DEFAULT(0),
    Failed int NOT NULL CONSTRAINT DF_BS_KqScheduleJob_Fail DEFAULT(0),
    Status tinyint NOT NULL CONSTRAINT DF_BS_KqScheduleJob_Status DEFAULT(0),
    Operator varchar(20) NULL,
    Create_Time datetime NOT NULL CONSTRAINT DF_BS_KqScheduleJob_Cr DEFAULT(GETDATE()),
    Finish_Time datetime NULL,
    Message varchar(400) NULL,
    CONSTRAINT PK_BS_KqScheduleJob PRIMARY KEY CLUSTERED (Job_ID)
);
GO
IF OBJECT_ID(N'dbo.BS_KqScheduleJobItem', N'U') IS NULL
CREATE TABLE dbo.BS_KqScheduleJobItem(
    ID_KEY bigint IDENTITY(1,1) NOT NULL,
    Job_ID bigint NOT NULL,
    Person_ID int NOT NULL,
    Worktime_Date varchar(10) NULL,
    Class_No varchar(6) NULL,
    Result tinyint NOT NULL CONSTRAINT DF_BS_KqScheduleJobItem_R DEFAULT(0),
    Message varchar(200) NULL,
    CONSTRAINT PK_BS_KqScheduleJobItem PRIMARY KEY CLUSTERED (ID_KEY)
);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqScheduleJobItem_Job' AND object_id=OBJECT_ID(N'dbo.BS_KqScheduleJobItem'))
CREATE INDEX IX_BS_KqScheduleJobItem_Job ON dbo.BS_KqScheduleJobItem(Job_ID, Result);
GO

/* 新增列：全部可空或带默认值，CS 端无需改动 */
IF COL_LENGTH(N'dbo.KQ_LeaveKind', N'BS_Is_Enable') IS NULL
ALTER TABLE dbo.KQ_LeaveKind ADD BS_Is_Enable bit NOT NULL CONSTRAINT DF_KQ_LeaveKind_Enable DEFAULT(1);
GO
IF COL_LENGTH(N'dbo.KQ_LeaveKind', N'BS_Sort_No') IS NULL
ALTER TABLE dbo.KQ_LeaveKind ADD BS_Sort_No int NOT NULL CONSTRAINT DF_KQ_LeaveKind_Sort DEFAULT(0);
GO
IF COL_LENGTH(N'dbo.KQ_LeaveKind', N'BS_Remark') IS NULL
ALTER TABLE dbo.KQ_LeaveKind ADD BS_Remark varchar(100) NULL;
GO
IF COL_LENGTH(N'dbo.KQ_Person', N'BS_Remark') IS NULL
ALTER TABLE dbo.KQ_Person ADD BS_Remark varchar(100) NULL;
GO

/* 新增索引：仅查询加速，不改变唯一性语义；已存在则跳过 */
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_KQ_SysParam_Code' AND object_id=OBJECT_ID(N'dbo.KQ_SysParam'))
CREATE INDEX IX_KQ_SysParam_Code ON dbo.KQ_SysParam(Param_Code) INCLUDE(Param_Value);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_KQ_DefineClassSub_Class_Date' AND object_id=OBJECT_ID(N'dbo.KQ_DefineClassSub'))
CREATE INDEX IX_KQ_DefineClassSub_Class_Date ON dbo.KQ_DefineClassSub(Class_No, Worktime_Date);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_KQ_Person_ClassNo' AND object_id=OBJECT_ID(N'dbo.KQ_Person'))
CREATE INDEX IX_KQ_Person_ClassNo ON dbo.KQ_Person(Class_No) INCLUDE(Person_State);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_KQ_RuleClassSub_Class' AND object_id=OBJECT_ID(N'dbo.KQ_RuleClassSub'))
CREATE INDEX IX_KQ_RuleClassSub_Class ON dbo.KQ_RuleClassSub(Class_No, Shift_ClassNo);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_ST_MOC_SysType' AND object_id=OBJECT_ID(N'dbo.ST_MOC'))
CREATE INDEX IX_ST_MOC_SysType ON dbo.ST_MOC(System_No, KQ_MocType);
GO

/* 34 项考勤规则参数元数据：按 Param_Code 判存在，现场已有自定义元数据不覆盖 */
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Late1S')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Late1S',N'迟到第1段开始(分钟)',N'late_early',1,0,1440,NULL,N'1',1,0,10,N'迟到第1段起止（分钟），结束不得小于开始');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Late1E')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Late1E',N'迟到第1段结束(分钟)',N'late_early',1,0,1440,NULL,N'5',1,0,11,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Late2S')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Late2S',N'迟到第2段开始(分钟)',N'late_early',1,0,1440,NULL,N'5',1,0,12,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Late2E')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Late2E',N'迟到第2段结束(分钟)',N'late_early',1,0,1440,NULL,N'10',1,0,13,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Late3S')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Late3S',N'迟到第3段开始(分钟)',N'late_early',1,0,1440,NULL,N'10',1,0,14,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Late3E')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Late3E',N'迟到第3段结束(分钟)',N'late_early',1,0,1440,NULL,N'30',1,0,15,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'IS_Deducte')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'IS_Deducte',N'迟到早退是否扣全勤',N'late_early',2,0,1,NULL,N'1',1,0,16,N'1 表示迟到/早退扣全勤，0 表示不扣');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'IsDeductLE')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'IsDeductLE',N'请假是否抵扣迟到早退',N'late_early',2,0,1,NULL,N'0',1,0,17,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Early1S')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Early1S',N'早退第1段开始(分钟)',N'late_early',1,0,1440,NULL,N'6',1,0,20,N'早退第1段起止（分钟），结束不得小于开始');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Early1E')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Early1E',N'早退第1段结束(分钟)',N'late_early',1,0,1440,NULL,N'10',1,0,21,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Early2S')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Early2S',N'早退第2段开始(分钟)',N'late_early',1,0,1440,NULL,N'10',1,0,22,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Early2E')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Early2E',N'早退第2段结束(分钟)',N'late_early',1,0,1440,NULL,N'11',1,0,23,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Early3S')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Early3S',N'早退第3段开始(分钟)',N'late_early',1,0,1440,NULL,N'10',1,0,24,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Early3E')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Early3E',N'早退第3段结束(分钟)',N'late_early',1,0,1440,NULL,N'30',1,0,25,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Brush_Time')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Brush_Time',N'重复刷卡去重分钟数',N'convert',1,0,120,NULL,N'0',1,0,30,N'同一人该分钟内多次刷卡按一次计');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'KQ_Card')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'KQ_Card',N'考勤卡位数',N'convert',1,5,10,NULL,N'10',1,0,31,N'卡号位数 5~10 位；决定卡号进制转换口径');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'MinToHour')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'MinToHour',N'分钟转小时方式',N'convert',2,0,1,NULL,N'0',1,0,32,N'0=按 1 或 0.5 小时取整（需设置 OneHour/HalfHour）；1=按分钟精确计算（由 Decimal 控制小数位）');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'OneHour')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'OneHour',N'折算1小时(分钟)',N'convert',1,1,1440,NULL,N'55',1,0,33,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'HalfHour')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'HalfHour',N'折算0.5小时(分钟)',N'convert',1,1,1440,NULL,N'25',1,0,34,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'HourToDay')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'HourToDay',N'小时转天方式',N'convert',2,0,1,NULL,N'1',1,0,35,N'0=按出勤比率折算 1 天/半天（需设置 OneDay/HalfDay/Absent_OneDay/Absent_HalfDay）；1=保留小数天数（由 Decimal 控制小数位）');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'OneDay')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'OneDay',N'出勤比率折算1天(%)',N'convert',1,0,100,NULL,N'80',1,0,36,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'HalfDay')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'HalfDay',N'出勤比率折算半天(%)',N'convert',1,0,100,NULL,N'20',1,0,37,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Absent_OneDay')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Absent_OneDay',N'旷工比率折算1天(%)',N'convert',1,0,100,NULL,N'75',1,0,38,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Absent_HalfDay')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Absent_HalfDay',N'旷工比率折算半天(%)',N'convert',1,0,100,NULL,N'25',1,0,39,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Decimal')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Decimal',N'工时保留小数位',N'convert',1,0,4,NULL,N'2',1,0,40,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Leave_Standard')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Leave_Standard',N'请假基准',N'leave_overtime',2,0,1,NULL,N'0',1,0,50,N'0=请假时长不超过应出勤，超出部分截断；1=以请假条为准，超出部分扣减实出勤');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Overtime_Standard')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Overtime_Standard',N'加班基准',N'leave_overtime',2,0,1,NULL,N'0',1,0,51,N'关=按考勤班段计算加班；开=以加班条为准（无加班条不计加班，取班段与加班条的较小值）');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'OverTimeBig')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'OverTimeBig',N'超过多少分钟计加班',N'leave_overtime',1,0,1440,NULL,N'29',1,0,52,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'OverTimeDay')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'OverTimeDay',N'加班多少小时折算1天',N'leave_overtime',1,1,24,NULL,N'8',1,0,53,NULL);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Is_Auditing')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Is_Auditing',N'启用请假加班审核流程',N'leave_overtime',2,0,1,NULL,N'0',1,0,54,N'开启后请假/加班需审核，联动微信端申请');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'KQ_OutIn')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'KQ_OutIn',N'外进判定机号下界',N'machine',1,1,99,NULL,N'61',1,0,60,N'机号 >= 该值视为外进');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'KQ_OutLeave')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'KQ_OutLeave',N'外出判定机号下界',N'machine',1,1,99,NULL,N'31',1,0,61,N'机号 >= 该值且 < 外进下界视为外出');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'LastMonthlyDate')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'LastMonthlyDate',N'最后一次月报处理日期',N'system',5,NULL,NULL,NULL,N'',1,1,70,N'由月报处理写入，决定能否结转；规则页只读');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'Is_SaturdayOrSunday')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'Is_SaturdayOrSunday',N'排班包含周六周日',N'system',2,0,1,NULL,N'0',1,1,71,N'由日历排班写入，规则页只读');
GO

/* 9100 段菜单（考勤管理-基础设置 8 页）与 33 条权限码映射（8 查看码 + 25 动作码；主键自增由表生成） */
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9100)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index) VALUES(9100,'BS','BS_9100',N'考勤管理',0,1,NULL,5);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9101)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index) VALUES(9101,'BS','BS_9101',N'基础设置',9100,1,NULL,1);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9102)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index) VALUES(9102,'BS','BS_910201',N'账套管理',9101,1,'/attendance/account',1);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9103)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index) VALUES(9103,'BS','BS_910202',N'考勤规则',9101,1,'/attendance/rule',2);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9104)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index) VALUES(9104,'BS','BS_910203',N'假种定义',9101,1,'/attendance/leave-type',3);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9105)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index) VALUES(9105,'BS','BS_910204',N'法定假定义',9101,1,'/attendance/holiday',4);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9106)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index) VALUES(9106,'BS','BS_910205',N'考勤机设置',9101,1,'/attendance/terminal',5);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9107)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index) VALUES(9107,'BS','BS_910206',N'人员考勤信息',9101,1,'/attendance/person',6);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9108)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index) VALUES(9108,'BS','BS_910207',N'班次设置',9101,1,'/attendance/shift',7);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9109)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index) VALUES(9109,'BS','BS_910208',N'安排班次',9101,1,'/attendance/schedule',8);
GO
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9102)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9102,'BS_910201','01234');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9103)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9103,'BS_910202','01');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9104)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9104,'BS_910203','0123');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9105)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9105,'BS_910204','01234');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9106)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9106,'BS_910205','01234');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9107)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9107,'BS_910206','0123');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9108)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9108,'BS_910207','01234');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9109)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9109,'BS_910208','0123');
GO
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9102 AND Right_ID=0)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9102,0,'attendance:account:view',NULL,N'BS考勤管理基础设置：查看');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9102 AND Right_ID=1)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9102,1,'attendance:account:create',NULL,N'BS考勤管理基础设置：新增');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9102 AND Right_ID=2)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9102,2,'attendance:account:carry',NULL,N'BS考勤管理基础设置：结转/转入');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9102 AND Right_ID=3)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9102,3,'attendance:account:delete',NULL,N'BS考勤管理基础设置：删除');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9102 AND Right_ID=4)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9102,4,'attendance:account:export',NULL,N'BS考勤管理基础设置：导出');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9103 AND Right_ID=0)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9103,0,'attendance:rule:view',NULL,N'BS考勤管理基础设置：查看');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9103 AND Right_ID=1)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9103,1,'attendance:rule:edit',NULL,N'BS考勤管理基础设置：编辑');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9104 AND Right_ID=0)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9104,0,'attendance:leaveType:view',NULL,N'BS考勤管理基础设置：查看');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9104 AND Right_ID=1)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9104,1,'attendance:leaveType:create',NULL,N'BS考勤管理基础设置：新增');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9104 AND Right_ID=2)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9104,2,'attendance:leaveType:update',NULL,N'BS考勤管理基础设置：修改');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9104 AND Right_ID=3)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9104,3,'attendance:leaveType:delete',NULL,N'BS考勤管理基础设置：删除');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9105 AND Right_ID=0)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9105,0,'attendance:holiday:view',NULL,N'BS考勤管理基础设置：查看');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9105 AND Right_ID=1)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9105,1,'attendance:holiday:create',NULL,N'BS考勤管理基础设置：新增');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9105 AND Right_ID=2)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9105,2,'attendance:holiday:update',NULL,N'BS考勤管理基础设置：修改');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9105 AND Right_ID=3)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9105,3,'attendance:holiday:delete',NULL,N'BS考勤管理基础设置：删除');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9105 AND Right_ID=4)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9105,4,'attendance:holiday:import',NULL,N'BS考勤管理基础设置：导入');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9106 AND Right_ID=0)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9106,0,'attendance:terminal:view',NULL,N'BS考勤管理基础设置：查看');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9106 AND Right_ID=1)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9106,1,'attendance:terminal:create',NULL,N'BS考勤管理基础设置：新增');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9106 AND Right_ID=2)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9106,2,'attendance:terminal:update',NULL,N'BS考勤管理基础设置：修改');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9106 AND Right_ID=3)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9106,3,'attendance:terminal:delete',NULL,N'BS考勤管理基础设置：删除');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9106 AND Right_ID=4)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9106,4,'attendance:terminal:test',NULL,N'BS考勤管理基础设置：联通测试');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9107 AND Right_ID=0)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9107,0,'attendance:person:view',NULL,N'BS考勤管理基础设置：查看');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9107 AND Right_ID=1)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9107,1,'attendance:person:update',NULL,N'BS考勤管理基础设置：修改');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9107 AND Right_ID=2)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9107,2,'attendance:person:batch',NULL,N'BS考勤管理基础设置：批量修改');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9107 AND Right_ID=3)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9107,3,'attendance:person:sync',NULL,N'BS考勤管理基础设置：同步');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9108 AND Right_ID=0)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9108,0,'attendance:shift:view',NULL,N'BS考勤管理基础设置：查看');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9108 AND Right_ID=1)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9108,1,'attendance:shift:create',NULL,N'BS考勤管理基础设置：新增');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9108 AND Right_ID=2)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9108,2,'attendance:shift:update',NULL,N'BS考勤管理基础设置：修改');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9108 AND Right_ID=3)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9108,3,'attendance:shift:delete',NULL,N'BS考勤管理基础设置：删除');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9108 AND Right_ID=4)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9108,4,'attendance:shift:preview',NULL,N'BS考勤管理基础设置：预览');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9109 AND Right_ID=0)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9109,0,'attendance:schedule:view',NULL,N'BS考勤管理基础设置：查看');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9109 AND Right_ID=1)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9109,1,'attendance:schedule:assign',NULL,N'BS考勤管理基础设置：按班次安排');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9109 AND Right_ID=2)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9109,2,'attendance:schedule:batch',NULL,N'BS考勤管理基础设置：日历排班');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9109 AND Right_ID=3)
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9109,3,'attendance:schedule:cancel',NULL,N'BS考勤管理基础设置：取消作业');
GO

/* 可选配置默认值（不覆盖现场已配置值） */
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Holiday.SyncToCs')
INSERT INTO dbo.BS_SysConfig(Config_Key,Config_Value,Remark,Update_Time) VALUES('Kq.Holiday.SyncToCs','0',N'年度法定假是否回写循环假KQ_Holiday（0默认否）',GETDATE());
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Schedule.AsyncThreshold')
INSERT INTO dbo.BS_SysConfig(Config_Key,Config_Value,Remark,Update_Time) VALUES('Kq.Schedule.AsyncThreshold','200',N'按班次安排超过该人数转异步作业',GETDATE());
GO

/* ============================================================================
   27. 考勤管理-异常处理（只增不删；均可重复执行，不修改六张 CS 既有单据表结构）
   覆盖：单据变更日志、批量登记作业头/明细（3 张 BS_ 表与 2 个索引）、
         9110–9116 菜单、9111–9116 权限位、27 个权限码映射、3 个配置默认值。
   ============================================================================ */

IF OBJECT_ID(N'dbo.BS_KqExceptionLog', N'U') IS NULL
CREATE TABLE dbo.BS_KqExceptionLog(
    ID_KEY      bigint IDENTITY(1,1) NOT NULL,
    Bill_Table  varchar(30)  NOT NULL,
    Bill_ID     int          NOT NULL,
    Action      tinyint      NOT NULL,
    Field_List  varchar(200) NULL,
    Old_Value   varchar(400) NULL,
    New_Value   varchar(400) NULL,
    Source      tinyint      NOT NULL CONSTRAINT DF_BS_KqExceptionLog_Src DEFAULT(2),
    Operator    varchar(20)  NULL,
    Op_Time     datetime     NOT NULL CONSTRAINT DF_BS_KqExceptionLog_Time DEFAULT(GETDATE()),
    Remark      varchar(200) NULL,
    CONSTRAINT PK_BS_KqExceptionLog PRIMARY KEY CLUSTERED (ID_KEY)
);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqExceptionLog_Bill' AND object_id=OBJECT_ID(N'dbo.BS_KqExceptionLog'))
CREATE INDEX IX_BS_KqExceptionLog_Bill ON dbo.BS_KqExceptionLog(Bill_Table, Bill_ID, Op_Time DESC);
GO

IF OBJECT_ID(N'dbo.BS_KqBatchJob', N'U') IS NULL
CREATE TABLE dbo.BS_KqBatchJob(
    Job_ID       bigint IDENTITY(1,1) NOT NULL,
    Job_Type     tinyint      NOT NULL,
    Account_Code varchar(10)  NOT NULL,
    Start_Date   varchar(10)  NULL,
    End_Date     varchar(10)  NULL,
    Class_No     varchar(6)   NULL,
    Kind_No      varchar(4)   NULL,
    Param_Desc   varchar(300) NULL,
    Total        int          NOT NULL CONSTRAINT DF_BS_KqBatchJob_Total DEFAULT(0),
    Done         int          NOT NULL CONSTRAINT DF_BS_KqBatchJob_Done DEFAULT(0),
    Failed       int          NOT NULL CONSTRAINT DF_BS_KqBatchJob_Fail DEFAULT(0),
    Status       tinyint      NOT NULL CONSTRAINT DF_BS_KqBatchJob_Status DEFAULT(0),
    Operator     varchar(20)  NULL,
    Create_Time  datetime     NOT NULL CONSTRAINT DF_BS_KqBatchJob_Cr DEFAULT(GETDATE()),
    Finish_Time  datetime     NULL,
    Message      varchar(400) NULL,
    CONSTRAINT PK_BS_KqBatchJob PRIMARY KEY CLUSTERED (Job_ID)
);
GO
IF OBJECT_ID(N'dbo.BS_KqBatchJobItem', N'U') IS NULL
CREATE TABLE dbo.BS_KqBatchJobItem(
    ID_KEY      bigint IDENTITY(1,1) NOT NULL,
    Job_ID      bigint       NOT NULL,
    Person_ID   int          NOT NULL,
    WorkDate    varchar(10)  NULL,
    Target_ID   int          NULL,
    Result      tinyint      NOT NULL CONSTRAINT DF_BS_KqBatchJobItem_R DEFAULT(0),
    Message     varchar(200) NULL,
    CONSTRAINT PK_BS_KqBatchJobItem PRIMARY KEY CLUSTERED (ID_KEY)
);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqBatchJobItem_Job' AND object_id=OBJECT_ID(N'dbo.BS_KqBatchJobItem'))
CREATE INDEX IX_BS_KqBatchJobItem_Job ON dbo.BS_KqBatchJobItem(Job_ID, Result);
GO

/* 异常处理菜单：9110（分组，父级 9100 考勤管理）→ 9111–9116 六个页面 */
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9110)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9110,'BS','BS_9110',N'异常处理',9100,1,NULL,2);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9111)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9111,'BS','BS_911001',N'请假登记',9110,1,'/attendance/leave',1);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9112)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9112,'BS','BS_911002',N'班次调整',9110,1,'/attendance/adjust',2);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9113)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9113,'BS','BS_911003',N'调休补班',9110,1,'/attendance/makeup',3);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9114)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9114,'BS','BS_911004',N'加班登记',9110,1,'/attendance/overtime',4);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9115)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9115,'BS','BS_911005',N'增补刷卡',9110,1,'/attendance/makeup-card',5);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9116)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9116,'BS','BS_911006',N'补出勤补加班',9110,1,'/attendance/supplement',6);
GO

/* 权限位：请假 7 位（含申请审批、解锁），其余按查看+动作；未审核/批量默认不改变既有角色授权 */
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9111)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9111,'BS_911001','0123456');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9112)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9112,'BS_911002','012');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9113)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9113,'BS_911003','01234');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9114)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9114,'BS_911004','0123');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9115)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9115,'BS_911005','0123');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9116)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9116,'BS_911006','0123');
GO

/* 27 个权限码映射（6 查看 + 19 模块动作 + apply:audit + exception:unlock） */
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9111 AND Right_ID='0')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9111,'0','attendance:leave:view',NULL,N'BS考勤异常处理：查看请假登记');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9111 AND Right_ID='1')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9111,'1','attendance:leave:create',NULL,N'BS考勤异常处理：新增请假登记');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9111 AND Right_ID='2')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9111,'2','attendance:leave:update',NULL,N'BS考勤异常处理：修改请假登记');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9111 AND Right_ID='3')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9111,'3','attendance:leave:delete',NULL,N'BS考勤异常处理：删除请假登记');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9111 AND Right_ID='4')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9111,'4','attendance:leave:batch',NULL,N'BS考勤异常处理：批量请假');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9111 AND Right_ID='5')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9111,'5','attendance:apply:audit',NULL,N'BS考勤异常处理：微信考勤申请审批');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9111 AND Right_ID='6')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9111,'6','attendance:exception:unlock',NULL,N'BS考勤异常处理：已审核单据解锁');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9112 AND Right_ID='0')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9112,'0','attendance:adjust:view',NULL,N'BS考勤异常处理：查看班次调整');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9112 AND Right_ID='1')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9112,'1','attendance:adjust:update',NULL,N'BS考勤异常处理：登记/修改/删除班次调整');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9112 AND Right_ID='2')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9112,'2','attendance:adjust:batch',NULL,N'BS考勤异常处理：批量班次调整/删除窗口调整');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9113 AND Right_ID='0')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9113,'0','attendance:makeup:view',NULL,N'BS考勤异常处理：查看调休补班');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9113 AND Right_ID='1')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9113,'1','attendance:makeup:create',NULL,N'BS考勤异常处理：新增调休补班');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9113 AND Right_ID='2')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9113,'2','attendance:makeup:update',NULL,N'BS考勤异常处理：修改调休补班');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9113 AND Right_ID='3')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9113,'3','attendance:makeup:delete',NULL,N'BS考勤异常处理：删除调休补班');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9113 AND Right_ID='4')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9113,'4','attendance:makeup:batch',NULL,N'BS考勤异常处理：批量调休补班');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9114 AND Right_ID='0')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9114,'0','attendance:overtime:view',NULL,N'BS考勤异常处理：查看加班登记');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9114 AND Right_ID='1')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9114,'1','attendance:overtime:create',NULL,N'BS考勤异常处理：新增加班登记');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9114 AND Right_ID='2')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9114,'2','attendance:overtime:update',NULL,N'BS考勤异常处理：修改加班登记');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9114 AND Right_ID='3')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9114,'3','attendance:overtime:delete',NULL,N'BS考勤异常处理：删除加班登记');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9115 AND Right_ID='0')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9115,'0','attendance:makeupCard:view',NULL,N'BS考勤异常处理：查看增补刷卡');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9115 AND Right_ID='1')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9115,'1','attendance:makeupCard:create',NULL,N'BS考勤异常处理：新增补卡登记');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9115 AND Right_ID='2')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9115,'2','attendance:makeupCard:update',NULL,N'BS考勤异常处理：修改补卡登记');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9115 AND Right_ID='3')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9115,'3','attendance:makeupCard:delete',NULL,N'BS考勤异常处理：删除补卡登记');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9116 AND Right_ID='0')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9116,'0','attendance:supplement:view',NULL,N'BS考勤异常处理：查看补出勤补加班');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9116 AND Right_ID='1')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9116,'1','attendance:supplement:create',NULL,N'BS考勤异常处理：新增补出勤补加班');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9116 AND Right_ID='2')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9116,'2','attendance:supplement:update',NULL,N'BS考勤异常处理：修改补出勤补加班');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9116 AND Right_ID='3')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9116,'3','attendance:supplement:delete',NULL,N'BS考勤异常处理：删除补出勤补加班');
GO

/* 可选配置默认值（不覆盖现场已配置值） */
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Exception.BatchSyncLimit')
INSERT INTO dbo.BS_SysConfig(Config_Key,Config_Value,Remark,Update_Time) VALUES('Kq.Exception.BatchSyncLimit','200',N'批量请假/班次调整同步执行人数或单元格阈值（默认200），超过转后台作业',GETDATE());
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Exception.BatchPageSize')
INSERT INTO dbo.BS_SysConfig(Config_Key,Config_Value,Remark,Update_Time) VALUES('Kq.Exception.BatchPageSize','50',N'异常处理后台作业每片处理条数（默认50）',GETDATE());
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Exception.AllowUnlock')
INSERT INTO dbo.BS_SysConfig(Config_Key,Config_Value,Remark,Update_Time) VALUES('Kq.Exception.AllowUnlock','1',N'是否允许解锁已审核单据后更正（1允许，0隐藏并拒绝解锁）',GETDATE());
GO

/*---------- 12.x 考勤规则参数元数据修正：纠正写反的说明、卡位数放宽到 5~10 ----------*/
UPDATE dbo.BS_KqParamMeta SET Value_Type=1, Min_Value=5, Max_Value=10, Options=NULL, Help_Text=N'卡号位数 5~10 位；决定卡号进制转换口径' WHERE Param_Code=N'KQ_Card';
UPDATE dbo.BS_KqParamMeta SET Display_Name=N'分钟转小时方式', Help_Text=N'0=按 1 或 0.5 小时取整（需设置 OneHour/HalfHour）；1=按分钟精确计算（由 Decimal 控制小数位）' WHERE Param_Code=N'MinToHour';
UPDATE dbo.BS_KqParamMeta SET Display_Name=N'小时转天方式', Help_Text=N'0=按出勤比率折算 1 天/半天（需设置 OneDay/HalfDay/Absent_OneDay/Absent_HalfDay）；1=保留小数天数（由 Decimal 控制小数位）' WHERE Param_Code=N'HourToDay';
UPDATE dbo.BS_KqParamMeta SET Help_Text=N'0=请假时长不超过应出勤，超出部分截断；1=以请假条为准，超出部分扣减实出勤' WHERE Param_Code=N'Leave_Standard';
UPDATE dbo.BS_KqParamMeta SET Display_Name=N'加班基准', Help_Text=N'关=按考勤班段计算加班；开=以加班条为准（无加班条不计加班，取班段与加班条的较小值）' WHERE Param_Code=N'Overtime_Standard';
UPDATE dbo.BS_KqParamMeta SET Help_Text=N'剩余分钟达到该阈值即按 1 小时计（MinToHour=0 时生效）' WHERE Param_Code=N'OneHour';
UPDATE dbo.BS_KqParamMeta SET Help_Text=N'剩余分钟达到该阈值即按 0.5 小时计（MinToHour=0 时生效）' WHERE Param_Code=N'HalfHour';
UPDATE dbo.BS_KqParamMeta SET Help_Text=N'出勤率达到该比率折算 1 天（HourToDay=0 时生效）' WHERE Param_Code=N'OneDay';
UPDATE dbo.BS_KqParamMeta SET Help_Text=N'出勤率达到该比率折算 0.5 天（HourToDay=0 时生效）' WHERE Param_Code=N'HalfDay';
UPDATE dbo.BS_KqParamMeta SET Help_Text=N'旷工率达到该比率折算 1 天（HourToDay=0 时生效）' WHERE Param_Code=N'Absent_OneDay';
UPDATE dbo.BS_KqParamMeta SET Help_Text=N'旷工率达到该比率折算 0.5 天（HourToDay=0 时生效）' WHERE Param_Code=N'Absent_HalfDay';
GO

/*---------- 12.x 异常处理：补齐加班登记/增补刷卡/补出勤补加班的批量权限码 ----------*/
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9114 AND Right_ID='4')
BEGIN
    INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9114,'4','attendance:overtime:batch',NULL,N'BS考勤异常处理：批量加班登记');
    UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9115 AND Right_ID='4')
BEGIN
    INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9115,'4','attendance:makeupCard:batch',NULL,N'BS考勤异常处理：批量增补刷卡');
    UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9116 AND Right_ID='4')
BEGIN
    INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9116,'4','attendance:supplement:batch',NULL,N'BS考勤异常处理：批量补出勤补加班');
    UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
GO

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

/* ============================================================================
   28. 考勤管理-考勤数据（只增不删；均可重复执行，不修改 KQ_Download/KQ_BrushCard/
       KQ_InOutData/KQ_Daily 及 History、ST_MOC、ST_Fingerprint 任何既有结构）
   覆盖：导入/整理作业 BS_KqDownloadJob、重算作业 BS_KqCalcJob、生物识别批次 BS_KqBioSyncLog、
         异步导出/派生计算共用作业 BS_KqReportJob；
         9130–9136 菜单、11 个权限码、默认配置。
   作业状态统一：0 待执行/排队、1 执行中、2 成功、3 部分失败、4 失败、5 已取消。
   ============================================================================ */

IF OBJECT_ID(N'dbo.BS_KqDownloadJob', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_KqDownloadJob (
        Job_ID        BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Account_Code  VARCHAR(20)   NOT NULL,
        Mode          VARCHAR(10)   NOT NULL,
        Source_File   VARCHAR(200)  NULL,
        Date_Bgn      VARCHAR(10)   NULL,
        Date_End      VARCHAR(10)   NULL,
        Status        TINYINT       NOT NULL DEFAULT(0),
        Progress      INT           NOT NULL DEFAULT(0),
        Total         INT           NOT NULL DEFAULT(0),
        Row_Inserted  INT           NOT NULL DEFAULT(0),
        Row_Dup       INT           NOT NULL DEFAULT(0),
        Row_Bad       INT           NOT NULL DEFAULT(0),
        Deleted_Rows  INT           NOT NULL DEFAULT(0),
        Written_Rows  INT           NOT NULL DEFAULT(0),
        Detail        NVARCHAR(MAX) NULL,
        Operator      VARCHAR(50)   NULL,
        Create_Time   DATETIME      NOT NULL DEFAULT(GETDATE()),
        Finish_Time   DATETIME      NULL
    );
END
GO
IF COL_LENGTH(N'dbo.BS_KqDownloadJob', N'Heartbeat_Time') IS NULL
    ALTER TABLE dbo.BS_KqDownloadJob ADD Heartbeat_Time DATETIME NULL;
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqDownloadJob_Time' AND object_id=OBJECT_ID(N'dbo.BS_KqDownloadJob'))
CREATE INDEX IX_BS_KqDownloadJob_Time ON dbo.BS_KqDownloadJob(Create_Time DESC);
GO

IF OBJECT_ID(N'dbo.BS_KqCalcJob', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_KqCalcJob (
        Job_ID        BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Account_Code  VARCHAR(20)   NOT NULL,
        Date_Bgn      VARCHAR(10)   NOT NULL,
        Date_End      VARCHAR(10)   NOT NULL,
        Person_Count  INT           NOT NULL DEFAULT(0),
        bAudit        BIT           NOT NULL DEFAULT(0),
        TableSuffix   VARCHAR(20)   NOT NULL DEFAULT(''),
        Status        TINYINT       NOT NULL DEFAULT(0),
        Progress      INT           NOT NULL DEFAULT(0),
        Total         INT           NOT NULL DEFAULT(0),
        Deleted_Rows  INT           NOT NULL DEFAULT(0),
        Inserted_Rows INT           NOT NULL DEFAULT(0),
        FailedSlices  NVARCHAR(MAX) NULL,
        Operator      VARCHAR(50)   NULL,
        Create_Time   DATETIME      NOT NULL DEFAULT(GETDATE()),
        Finish_Time   DATETIME      NULL
    );
END
GO
IF COL_LENGTH(N'dbo.BS_KqCalcJob', N'Param_Json') IS NULL
    ALTER TABLE dbo.BS_KqCalcJob ADD Param_Json NVARCHAR(MAX) NULL;
GO
IF COL_LENGTH(N'dbo.BS_KqCalcJob', N'Message') IS NULL
    ALTER TABLE dbo.BS_KqCalcJob ADD Message NVARCHAR(500) NULL;
GO
IF COL_LENGTH(N'dbo.BS_KqCalcJob', N'Heartbeat_Time') IS NULL
    ALTER TABLE dbo.BS_KqCalcJob ADD Heartbeat_Time DATETIME NULL;
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqCalcJob_Time' AND object_id=OBJECT_ID(N'dbo.BS_KqCalcJob'))
CREATE INDEX IX_BS_KqCalcJob_Time ON dbo.BS_KqCalcJob(Create_Time DESC);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqCalcJob_AccountStatus' AND object_id=OBJECT_ID(N'dbo.BS_KqCalcJob'))
CREATE INDEX IX_BS_KqCalcJob_AccountStatus ON dbo.BS_KqCalcJob(Account_Code, Status);
GO

IF OBJECT_ID(N'dbo.BS_KqBioSyncLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_KqBioSyncLog (
        Log_ID        BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        MOC_No        VARCHAR(20)   NOT NULL,
        Batch_No      VARCHAR(32)   NOT NULL,
        Op_Type       TINYINT       NOT NULL,
        Person_Total  INT           NOT NULL DEFAULT(0),
        Success_Count INT           NOT NULL DEFAULT(0),
        Fail_Count    INT           NOT NULL DEFAULT(0),
        Start_Time    DATETIME      NOT NULL DEFAULT(GETDATE()),
        End_Time      DATETIME      NULL,
        Result_Detail NVARCHAR(MAX) NULL,
        Operator      VARCHAR(50)   NULL
    );
END
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='UQ_BS_KqBioSyncLog_Batch' AND object_id=OBJECT_ID(N'dbo.BS_KqBioSyncLog'))
   AND NOT EXISTS(SELECT Batch_No FROM dbo.BS_KqBioSyncLog GROUP BY Batch_No HAVING COUNT(1)>1)
CREATE UNIQUE INDEX UQ_BS_KqBioSyncLog_Batch ON dbo.BS_KqBioSyncLog(Batch_No);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqBioSyncLog_Moc' AND object_id=OBJECT_ID(N'dbo.BS_KqBioSyncLog'))
CREATE INDEX IX_BS_KqBioSyncLog_Moc ON dbo.BS_KqBioSyncLog(MOC_No, Start_Time DESC);
GO

/* 考勤数据异步导出与统计报表导出/生成月报/年报汇总共用作业表（纯 BS 表，与消费 BS_ReportJob 完全隔离） */
IF OBJECT_ID(N'dbo.BS_KqReportJob', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_KqReportJob (
        Job_ID        BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Job_Type      VARCHAR(30)   NOT NULL,
        Report_Key    VARCHAR(40)   NOT NULL,
        Account_Code  VARCHAR(20)   NOT NULL,
        Param_Json    NVARCHAR(MAX) NULL,
        Status        TINYINT       NOT NULL DEFAULT(0),
        Progress      INT           NOT NULL DEFAULT(0),
        Total         INT           NOT NULL DEFAULT(0),
        Row_Count     INT           NOT NULL DEFAULT(0),
        File_Name     NVARCHAR(400) NULL,
        File_Path     NVARCHAR(800) NULL,
        File_Size     BIGINT        NULL,
        Error_Msg     NVARCHAR(800) NULL,
        Detail_Json   NVARCHAR(MAX) NULL,
        Operator      VARCHAR(50)   NULL,
        Create_Time   DATETIME      NOT NULL DEFAULT(GETDATE()),
        Start_Time    DATETIME      NULL,
        Finish_Time   DATETIME      NULL,
        Expire_Time   DATETIME      NULL,
        Heartbeat_Time DATETIME     NULL
    );
END
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqReportJob_Time' AND object_id=OBJECT_ID(N'dbo.BS_KqReportJob'))
CREATE INDEX IX_BS_KqReportJob_Time ON dbo.BS_KqReportJob(Create_Time DESC);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqReportJob_Key_Account' AND object_id=OBJECT_ID(N'dbo.BS_KqReportJob'))
CREATE INDEX IX_BS_KqReportJob_Key_Account ON dbo.BS_KqReportJob(Job_Type, Report_Key, Account_Code, Status);
GO

/* 考勤数据菜单：9130（分组，父级 9100 考勤管理）→ 9131–9136 六个页面（避免与 9110–9116、9120–9123 冲突） */
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9130)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9130,'BS','BS_9130',N'考勤数据',9100,1,NULL,2);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9131)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9131,'BS','BS_913101',N'考勤数据导入与整理',9130,1,'/attendance/download',1);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9132)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9132,'BS','BS_913102',N'原始刷卡数据',9130,1,'/attendance/raw',2);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9133)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9133,'BS','BS_913103',N'外进外出数据',9130,1,'/attendance/out',3);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9134)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9134,'BS','BS_913104',N'每日考勤',9130,1,'/attendance/daily',4);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9135)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9135,'BS','BS_913105',N'历史考勤',9130,1,'/attendance/history',5);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9136)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9136,'BS','BS_913106',N'生物识别考勤机管理',9130,1,'/attendance/biometric',6);
GO

IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9131)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9131,'BS_913101','012');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9132)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9132,'BS_913102','0');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9133)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9133,'BS_913103','0');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9134)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9134,'BS_913104','01');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9135)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9135,'BS_913105','0');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9136)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9136,'BS_913106','012');
GO

IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9131 AND Right_ID='0')
BEGIN
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9131,'0','attendance:download:view',NULL,N'BS考勤数据：查看导入与整理');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9131,'1','attendance:download:import',NULL,N'BS考勤数据：文件导入与设备回读记录');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9131,'2','attendance:download:deal',NULL,N'BS考勤数据：整理考勤数据（重建刷卡串与进出串）');
UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9132 AND Right_ID='0')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9132,'0','attendance:raw:view',NULL,N'BS考勤数据：查看原始刷卡数据');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9133 AND Right_ID='0')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9133,'0','attendance:out:view',NULL,N'BS考勤数据：查看外进外出数据');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9134 AND Right_ID='0')
BEGIN
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9134,'0','attendance:daily:view',NULL,N'BS考勤数据：查看每日考勤');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9134,'1','attendance:daily:calc',NULL,N'BS考勤数据：发起每日考勤重算');
UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9135 AND Right_ID='0')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9135,'0','attendance:history:view',NULL,N'BS考勤数据：查看历史考勤');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9136 AND Right_ID='0')
BEGIN
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9136,'0','attendance:biometric:view',NULL,N'BS考勤数据：查看生物识别考勤机');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9136,'1','attendance:biometric:sync',NULL,N'BS考勤数据：生物识别机下发人员与模板');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9136,'2','attendance:biometric:delete',NULL,N'BS考勤数据：从生物识别设备删除人员');
UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
GO

IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Data.CalcBatchSize')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Data.CalcBatchSize','200',N'考勤每日重算每片人数上限');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Data.DealMaxDays')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Data.DealMaxDays','31',N'考勤数据单次整理最大天数');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Data.CalcMaxDaysAll')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Data.CalcMaxDaysAll','31',N'全部人员重算最大天数');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Data.CalcMaxDaysOther')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Data.CalcMaxDaysOther','92',N'单人/部分人员重算最大天数');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Bio.DefaultCapacity')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Bio.DefaultCapacity','5000',N'生物识别考勤机默认容量');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Bio.ReadbackTimeoutSec')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Bio.ReadbackTimeoutSec','180',N'生物识别机手动回读超时秒数');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Data.ExportMaxRows')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Data.ExportMaxRows','200000',N'考勤数据单次导出最大行数');
GO

/* ============================================================================
   29. 考勤管理-统计报表（只增不删；报表主表 KQ_Daily/KQ_Monthly/KQ_Yearly/KQ_ModifyMonthly 零改动）
   说明：既有 BS_ReportSnapshot/BS_ReportJob 为消费报表专用结构，本册新建考勤独立的
         BS_KqReportSnapshot 与 BS_KqMonthlyEditLog（导出/派生作业复用第28节 BS_KqReportJob）。
         9120–9123 菜单、8 个权限码、3 个配置默认值。
   ============================================================================ */

IF OBJECT_ID(N'dbo.BS_KqMonthlyEditLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_KqMonthlyEditLog(
        ID_KEY       bigint IDENTITY(1,1) NOT NULL,
        Person_ID    int          NOT NULL,
        Account_Code varchar(20)  NOT NULL,
        Action       tinyint      NOT NULL,
        Column_Name  varchar(40)  NULL,
        Old_Value    float        NULL,
        New_Value    float        NULL,
        Batch_ID     bigint       NULL,
        Operator     varchar(20)  NULL,
        Op_Time      datetime     NOT NULL CONSTRAINT DF_BS_KqMonthlyEditLog_Time DEFAULT(GETDATE()),
        Remark       varchar(200) NULL,
        CONSTRAINT PK_BS_KqMonthlyEditLog PRIMARY KEY CLUSTERED (ID_KEY)
    );
END
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqMonthlyEditLog_Person' AND object_id=OBJECT_ID(N'dbo.BS_KqMonthlyEditLog'))
CREATE INDEX IX_BS_KqMonthlyEditLog_Person ON dbo.BS_KqMonthlyEditLog(Person_ID, Account_Code, Op_Time DESC);
GO

IF OBJECT_ID(N'dbo.BS_KqReportSnapshot', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_KqReportSnapshot(
        Snapshot_ID    bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Report_Type    varchar(20)   NOT NULL,
        Account_Code   varchar(20)   NOT NULL,
        Accounts_Json  nvarchar(500) NULL,
        Condition_Json nvarchar(max) NULL,
        Schema_Version varchar(20)   NOT NULL DEFAULT('kq-report-1.0'),
        Row_Count      int           NOT NULL DEFAULT(0),
        Checksum       varchar(64)   NULL,
        File_Name      nvarchar(400) NULL,
        File_Path      nvarchar(800) NULL,
        Operator       varchar(50)   NULL,
        Create_Time    datetime      NOT NULL DEFAULT(GETDATE()),
        Remark         nvarchar(300) NULL
    );
END
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqReportSnapshot_Type_Time' AND object_id=OBJECT_ID(N'dbo.BS_KqReportSnapshot'))
CREATE INDEX IX_BS_KqReportSnapshot_Type_Time ON dbo.BS_KqReportSnapshot(Report_Type, Create_Time DESC);
GO

IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9120)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9120,'BS','BS_9120',N'统计报表',9100,1,NULL,4);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9121)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9121,'BS','BS_912001',N'考勤日报表',9120,1,'/attendance/report/daily',1);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9122)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9122,'BS','BS_912002',N'考勤月报表',9120,1,'/attendance/report/month',2);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9123)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9123,'BS','BS_912003',N'考勤年报表',9120,1,'/attendance/report/year',3);
GO

IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9121)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9121,'BS_912001','012');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9122)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9122,'BS_912002','012');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9123)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9123,'BS_912003','01');
GO

IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9121 AND Right_ID='0')
BEGIN
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9121,'0','attendance:report:daily',NULL,N'BS统计报表：查看考勤日报表');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9121,'1','attendance:report:export',NULL,N'BS统计报表：导出报表');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9121,'2','attendance:report:snapshot',NULL,N'BS统计报表：生成报表快照');
UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9122 AND Right_ID='0')
BEGIN
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9122,'0','attendance:report:month',NULL,N'BS统计报表：查看考勤月报表');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9122,'1','attendance:report:month:adjust',NULL,N'BS统计报表：月报修正（留痕）');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9122,'2','attendance:report:month:calc',NULL,N'BS统计报表：生成月报并更新 LastMonthlyDate');
UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9123 AND Right_ID='0')
BEGIN
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9123,'0','attendance:report:year',NULL,N'BS统计报表：查看考勤年报表');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9123,'1','attendance:report:year:total',NULL,N'BS统计报表：按账套集合汇总年表');
UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
GO

IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Report.ExportSyncLimit')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Report.ExportSyncLimit','5000',N'报表同步导出阈值（超过转异步作业）');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Report.SnapshotKeep')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Report.SnapshotKeep','20',N'报表快照保留次数（超出仅删文件保留元数据）');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Monthly.CustomNames')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Monthly.CustomNames',N'["记号A上班次数","记号B上班次数","记号C上班次数","记号D上班次数","记号E上班次数","记号F上班次数","记号G上班次数","记号H上班次数","记号I上班次数","记号J上班次数","记号K上班次数","记号L上班次数"]',N'月报记号 A-L 上班次数列显示名称（JSON 数组，空项显示记号X上班次数）');
GO

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

/* ============================================================================
   28. 考勤管理-考勤数据（只增不删；均可重复执行，不修改 KQ_Download/KQ_BrushCard/
       KQ_InOutData/KQ_Daily 及 History、ST_MOC、ST_Fingerprint 任何既有结构）
   覆盖：导入/整理作业 BS_KqDownloadJob、重算作业 BS_KqCalcJob、生物识别批次 BS_KqBioSyncLog、
         异步导出/派生计算共用作业 BS_KqReportJob；
         9130–9136 菜单、11 个权限码、默认配置。
   作业状态统一：0 待执行/排队、1 执行中、2 成功、3 部分失败、4 失败、5 已取消。
   ============================================================================ */

IF OBJECT_ID(N'dbo.BS_KqDownloadJob', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_KqDownloadJob (
        Job_ID        BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Account_Code  VARCHAR(20)   NOT NULL,
        Mode          VARCHAR(10)   NOT NULL,
        Source_File   VARCHAR(200)  NULL,
        Date_Bgn      VARCHAR(10)   NULL,
        Date_End      VARCHAR(10)   NULL,
        Status        TINYINT       NOT NULL DEFAULT(0),
        Progress      INT           NOT NULL DEFAULT(0),
        Total         INT           NOT NULL DEFAULT(0),
        Row_Inserted  INT           NOT NULL DEFAULT(0),
        Row_Dup       INT           NOT NULL DEFAULT(0),
        Row_Bad       INT           NOT NULL DEFAULT(0),
        Deleted_Rows  INT           NOT NULL DEFAULT(0),
        Written_Rows  INT           NOT NULL DEFAULT(0),
        Detail        NVARCHAR(MAX) NULL,
        Operator      VARCHAR(50)   NULL,
        Create_Time   DATETIME      NOT NULL DEFAULT(GETDATE()),
        Finish_Time   DATETIME      NULL
    );
END
GO
IF COL_LENGTH(N'dbo.BS_KqDownloadJob', N'Heartbeat_Time') IS NULL
    ALTER TABLE dbo.BS_KqDownloadJob ADD Heartbeat_Time DATETIME NULL;
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqDownloadJob_Time' AND object_id=OBJECT_ID(N'dbo.BS_KqDownloadJob'))
CREATE INDEX IX_BS_KqDownloadJob_Time ON dbo.BS_KqDownloadJob(Create_Time DESC);
GO

IF OBJECT_ID(N'dbo.BS_KqCalcJob', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_KqCalcJob (
        Job_ID        BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Account_Code  VARCHAR(20)   NOT NULL,
        Date_Bgn      VARCHAR(10)   NOT NULL,
        Date_End      VARCHAR(10)   NOT NULL,
        Person_Count  INT           NOT NULL DEFAULT(0),
        bAudit        BIT           NOT NULL DEFAULT(0),
        TableSuffix   VARCHAR(20)   NOT NULL DEFAULT(''),
        Status        TINYINT       NOT NULL DEFAULT(0),
        Progress      INT           NOT NULL DEFAULT(0),
        Total         INT           NOT NULL DEFAULT(0),
        Deleted_Rows  INT           NOT NULL DEFAULT(0),
        Inserted_Rows INT           NOT NULL DEFAULT(0),
        FailedSlices  NVARCHAR(MAX) NULL,
        Operator      VARCHAR(50)   NULL,
        Create_Time   DATETIME      NOT NULL DEFAULT(GETDATE()),
        Finish_Time   DATETIME      NULL
    );
END
GO
IF COL_LENGTH(N'dbo.BS_KqCalcJob', N'Param_Json') IS NULL
    ALTER TABLE dbo.BS_KqCalcJob ADD Param_Json NVARCHAR(MAX) NULL;
GO
IF COL_LENGTH(N'dbo.BS_KqCalcJob', N'Message') IS NULL
    ALTER TABLE dbo.BS_KqCalcJob ADD Message NVARCHAR(500) NULL;
GO
IF COL_LENGTH(N'dbo.BS_KqCalcJob', N'Heartbeat_Time') IS NULL
    ALTER TABLE dbo.BS_KqCalcJob ADD Heartbeat_Time DATETIME NULL;
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqCalcJob_Time' AND object_id=OBJECT_ID(N'dbo.BS_KqCalcJob'))
CREATE INDEX IX_BS_KqCalcJob_Time ON dbo.BS_KqCalcJob(Create_Time DESC);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqCalcJob_AccountStatus' AND object_id=OBJECT_ID(N'dbo.BS_KqCalcJob'))
CREATE INDEX IX_BS_KqCalcJob_AccountStatus ON dbo.BS_KqCalcJob(Account_Code, Status);
GO

IF OBJECT_ID(N'dbo.BS_KqBioSyncLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_KqBioSyncLog (
        Log_ID        BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        MOC_No        VARCHAR(20)   NOT NULL,
        Batch_No      VARCHAR(32)   NOT NULL,
        Op_Type       TINYINT       NOT NULL,
        Person_Total  INT           NOT NULL DEFAULT(0),
        Success_Count INT           NOT NULL DEFAULT(0),
        Fail_Count    INT           NOT NULL DEFAULT(0),
        Start_Time    DATETIME      NOT NULL DEFAULT(GETDATE()),
        End_Time      DATETIME      NULL,
        Result_Detail NVARCHAR(MAX) NULL,
        Operator      VARCHAR(50)   NULL
    );
END
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='UQ_BS_KqBioSyncLog_Batch' AND object_id=OBJECT_ID(N'dbo.BS_KqBioSyncLog'))
   AND NOT EXISTS(SELECT Batch_No FROM dbo.BS_KqBioSyncLog GROUP BY Batch_No HAVING COUNT(1)>1)
CREATE UNIQUE INDEX UQ_BS_KqBioSyncLog_Batch ON dbo.BS_KqBioSyncLog(Batch_No);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqBioSyncLog_Moc' AND object_id=OBJECT_ID(N'dbo.BS_KqBioSyncLog'))
CREATE INDEX IX_BS_KqBioSyncLog_Moc ON dbo.BS_KqBioSyncLog(MOC_No, Start_Time DESC);
GO

/* 考勤数据异步导出与统计报表导出/生成月报/年报汇总共用作业表（纯 BS 表，与消费 BS_ReportJob 完全隔离） */
IF OBJECT_ID(N'dbo.BS_KqReportJob', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_KqReportJob (
        Job_ID        BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Job_Type      VARCHAR(30)   NOT NULL,
        Report_Key    VARCHAR(40)   NOT NULL,
        Account_Code  VARCHAR(20)   NOT NULL,
        Param_Json    NVARCHAR(MAX) NULL,
        Status        TINYINT       NOT NULL DEFAULT(0),
        Progress      INT           NOT NULL DEFAULT(0),
        Total         INT           NOT NULL DEFAULT(0),
        Row_Count     INT           NOT NULL DEFAULT(0),
        File_Name     NVARCHAR(400) NULL,
        File_Path     NVARCHAR(800) NULL,
        File_Size     BIGINT        NULL,
        Error_Msg     NVARCHAR(800) NULL,
        Detail_Json   NVARCHAR(MAX) NULL,
        Operator      VARCHAR(50)   NULL,
        Create_Time   DATETIME      NOT NULL DEFAULT(GETDATE()),
        Start_Time    DATETIME      NULL,
        Finish_Time   DATETIME      NULL,
        Expire_Time   DATETIME      NULL,
        Heartbeat_Time DATETIME     NULL
    );
END
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqReportJob_Time' AND object_id=OBJECT_ID(N'dbo.BS_KqReportJob'))
CREATE INDEX IX_BS_KqReportJob_Time ON dbo.BS_KqReportJob(Create_Time DESC);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqReportJob_Key_Account' AND object_id=OBJECT_ID(N'dbo.BS_KqReportJob'))
CREATE INDEX IX_BS_KqReportJob_Key_Account ON dbo.BS_KqReportJob(Job_Type, Report_Key, Account_Code, Status);
GO

/* 考勤数据菜单：9130（分组，父级 9100 考勤管理）→ 9131–9136 六个页面（避免与 9110–9116、9120–9123 冲突）
   注意：ST_MenuInfo 触发器 st_tg_ManageRight 会自动写一行 ST_RightInfo(Right_Values='0')，因此权限位统一用 UPDATE/INSERT 兜底 */
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9130)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9130,'BS','BS_9130',N'考勤数据',9100,1,NULL,2);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9131)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9131,'BS','BS_913101',N'考勤数据导入与整理',9130,1,'/attendance/download',1);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9132)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9132,'BS','BS_913102',N'原始刷卡数据',9130,1,'/attendance/raw',2);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9133)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9133,'BS','BS_913103',N'外进外出数据',9130,1,'/attendance/out',3);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9134)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9134,'BS','BS_913104',N'每日考勤',9130,1,'/attendance/daily',4);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9135)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9135,'BS','BS_913105',N'历史考勤',9130,1,'/attendance/history',5);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9136)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9136,'BS','BS_913106',N'生物识别考勤机管理',9130,1,'/attendance/biometric',6);
GO

IF EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9131) AND NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9131)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9131,'BS_913101','0');
UPDATE dbo.ST_RightInfo SET Form_Name='BS_913101', Right_Values='012' WHERE Menu_ID=9131;
IF EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9132) AND NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9132)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9132,'BS_913102','0');
UPDATE dbo.ST_RightInfo SET Form_Name='BS_913102', Right_Values='0' WHERE Menu_ID=9132;
IF EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9133) AND NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9133)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9133,'BS_913103','0');
UPDATE dbo.ST_RightInfo SET Form_Name='BS_913103', Right_Values='0' WHERE Menu_ID=9133;
IF EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9134) AND NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9134)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9134,'BS_913104','0');
UPDATE dbo.ST_RightInfo SET Form_Name='BS_913104', Right_Values='01' WHERE Menu_ID=9134;
IF EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9135) AND NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9135)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9135,'BS_913105','0');
UPDATE dbo.ST_RightInfo SET Form_Name='BS_913105', Right_Values='0' WHERE Menu_ID=9135;
IF EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9136) AND NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9136)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9136,'BS_913106','0');
UPDATE dbo.ST_RightInfo SET Form_Name='BS_913106', Right_Values='012' WHERE Menu_ID=9136;
GO

IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightValue WHERE Form_Name='BS_913101' AND Right_ID=1) INSERT INTO dbo.ST_RightValue(Right_ID,Form_Name,Right_Name) VALUES(1,'BS_913101',N'文件导入/回读');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightValue WHERE Form_Name='BS_913101' AND Right_ID=2) INSERT INTO dbo.ST_RightValue(Right_ID,Form_Name,Right_Name) VALUES(2,'BS_913101',N'整理重建');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightValue WHERE Form_Name='BS_913104' AND Right_ID=1) INSERT INTO dbo.ST_RightValue(Right_ID,Form_Name,Right_Name) VALUES(1,'BS_913104',N'重算每日考勤');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightValue WHERE Form_Name='BS_913106' AND Right_ID=1) INSERT INTO dbo.ST_RightValue(Right_ID,Form_Name,Right_Name) VALUES(1,'BS_913106',N'下发名单模板');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightValue WHERE Form_Name='BS_913106' AND Right_ID=2) INSERT INTO dbo.ST_RightValue(Right_ID,Form_Name,Right_Name) VALUES(2,'BS_913106',N'删除设备人员');
UPDATE dbo.ST_RoleRight SET Right_Values='012' WHERE Role_No='Administrators' AND Menu_ID IN (9131,9136) AND ISNULL(Right_Values,'') NOT LIKE '%1%';
UPDATE dbo.ST_RoleRight SET Right_Values='01' WHERE Role_No='Administrators' AND Menu_ID=9134 AND ISNULL(Right_Values,'') NOT LIKE '%1%';
GO

IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9131 AND Right_ID='0')
BEGIN
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9131,'0','attendance:download:view',NULL,N'BS考勤数据：查看导入与整理');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9131,'1','attendance:download:import',NULL,N'BS考勤数据：文件导入与设备回读记录');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9131,'2','attendance:download:deal',NULL,N'BS考勤数据：整理考勤数据（重建刷卡串与进出串）');
UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9132 AND Right_ID='0')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9132,'0','attendance:raw:view',NULL,N'BS考勤数据：查看原始刷卡数据');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9133 AND Right_ID='0')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9133,'0','attendance:out:view',NULL,N'BS考勤数据：查看外进外出数据');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9134 AND Right_ID='0')
BEGIN
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9134,'0','attendance:daily:view',NULL,N'BS考勤数据：查看每日考勤');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9134,'1','attendance:daily:calc',NULL,N'BS考勤数据：发起每日考勤重算');
UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9135 AND Right_ID='0')
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9135,'0','attendance:history:view',NULL,N'BS考勤数据：查看历史考勤');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9136 AND Right_ID='0')
BEGIN
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9136,'0','attendance:biometric:view',NULL,N'BS考勤数据：查看生物识别考勤机');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9136,'1','attendance:biometric:sync',NULL,N'BS考勤数据：生物识别机下发人员与模板');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9136,'2','attendance:biometric:delete',NULL,N'BS考勤数据：从生物识别设备删除人员');
UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
GO

IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Data.CalcBatchSize')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Data.CalcBatchSize','200',N'考勤每日重算每片人数上限');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Data.DealMaxDays')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Data.DealMaxDays','31',N'考勤数据单次整理最大天数');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Data.CalcMaxDaysAll')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Data.CalcMaxDaysAll','31',N'全部人员重算最大天数');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Data.CalcMaxDaysOther')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Data.CalcMaxDaysOther','92',N'单人/部分人员重算最大天数');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Bio.DefaultCapacity')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Bio.DefaultCapacity','5000',N'生物识别考勤机默认容量');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Bio.ReadbackTimeoutSec')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Bio.ReadbackTimeoutSec','180',N'生物识别机手动回读超时秒数');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Data.ExportMaxRows')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Data.ExportMaxRows','200000',N'考勤数据单次导出最大行数');
GO

/* ============================================================================
   29. 考勤管理-统计报表（只增不删；报表主表 KQ_Daily/KQ_Monthly/KQ_Yearly/KQ_ModifyMonthly 零改动）
   说明：既有 BS_ReportSnapshot/BS_ReportJob 为消费报表专用结构，本册新建考勤独立的
         BS_KqReportSnapshot 与 BS_KqMonthlyEditLog（导出/派生作业复用第28节 BS_KqReportJob）。
         9120–9123 菜单、8 个权限码、3 个配置默认值。
   ============================================================================ */

IF OBJECT_ID(N'dbo.BS_KqMonthlyEditLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_KqMonthlyEditLog(
        ID_KEY       bigint IDENTITY(1,1) NOT NULL,
        Person_ID    int          NOT NULL,
        Account_Code varchar(20)  NOT NULL,
        Action       tinyint      NOT NULL,
        Column_Name  varchar(40)  NULL,
        Old_Value    float        NULL,
        New_Value    float        NULL,
        Batch_ID     bigint       NULL,
        Operator     varchar(20)  NULL,
        Op_Time      datetime     NOT NULL CONSTRAINT DF_BS_KqMonthlyEditLog_Time DEFAULT(GETDATE()),
        Remark       varchar(200) NULL,
        CONSTRAINT PK_BS_KqMonthlyEditLog PRIMARY KEY CLUSTERED (ID_KEY)
    );
END
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqMonthlyEditLog_Person' AND object_id=OBJECT_ID(N'dbo.BS_KqMonthlyEditLog'))
CREATE INDEX IX_BS_KqMonthlyEditLog_Person ON dbo.BS_KqMonthlyEditLog(Person_ID, Account_Code, Op_Time DESC);
GO

IF OBJECT_ID(N'dbo.BS_KqReportSnapshot', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BS_KqReportSnapshot(
        Snapshot_ID    bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Report_Type    varchar(20)   NOT NULL,
        Account_Code   varchar(20)   NOT NULL,
        Accounts_Json  nvarchar(500) NULL,
        Condition_Json nvarchar(max) NULL,
        Schema_Version varchar(20)   NOT NULL DEFAULT('kq-report-1.0'),
        Row_Count      int           NOT NULL DEFAULT(0),
        Checksum       varchar(64)   NULL,
        File_Name      nvarchar(400) NULL,
        File_Path      nvarchar(800) NULL,
        Operator       varchar(50)   NULL,
        Create_Time    datetime      NOT NULL DEFAULT(GETDATE()),
        Remark         nvarchar(300) NULL
    );
END
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE name='IX_BS_KqReportSnapshot_Type_Time' AND object_id=OBJECT_ID(N'dbo.BS_KqReportSnapshot'))
CREATE INDEX IX_BS_KqReportSnapshot_Type_Time ON dbo.BS_KqReportSnapshot(Report_Type, Create_Time DESC);
GO

IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9120)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9120,'BS','BS_9120',N'统计报表',9100,1,NULL,4);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9121)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9121,'BS','BS_912001',N'考勤日报表',9120,1,'/attendance/report/daily',1);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9122)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9122,'BS','BS_912002',N'考勤月报表',9120,1,'/attendance/report/month',2);
IF NOT EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9123)
INSERT INTO dbo.ST_MenuInfo(Menu_ID,System_No,Menu_No,Menu_Name,Para_ID,Call_Mode,Form_Name,Menu_Index)
VALUES(9123,'BS','BS_912003',N'考勤年报表',9120,1,'/attendance/report/year',3);
GO

IF EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9121) AND NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9121)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9121,'BS_912001','0');
UPDATE dbo.ST_RightInfo SET Form_Name='BS_912001', Right_Values='012' WHERE Menu_ID=9121;
IF EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9122) AND NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9122)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9122,'BS_912002','0');
UPDATE dbo.ST_RightInfo SET Form_Name='BS_912002', Right_Values='012' WHERE Menu_ID=9122;
IF EXISTS(SELECT 1 FROM dbo.ST_MenuInfo WHERE Menu_ID=9123) AND NOT EXISTS(SELECT 1 FROM dbo.ST_RightInfo WHERE Menu_ID=9123)
INSERT INTO dbo.ST_RightInfo(Menu_ID,Form_Name,Right_Values) VALUES(9123,'BS_912003','0');
UPDATE dbo.ST_RightInfo SET Form_Name='BS_912003', Right_Values='01' WHERE Menu_ID=9123;
GO

IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightValue WHERE Form_Name='BS_912001' AND Right_ID=1) INSERT INTO dbo.ST_RightValue(Right_ID,Form_Name,Right_Name) VALUES(1,'BS_912001',N'导出报表');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightValue WHERE Form_Name='BS_912001' AND Right_ID=2) INSERT INTO dbo.ST_RightValue(Right_ID,Form_Name,Right_Name) VALUES(2,'BS_912001',N'生成快照');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightValue WHERE Form_Name='BS_912002' AND Right_ID=1) INSERT INTO dbo.ST_RightValue(Right_ID,Form_Name,Right_Name) VALUES(1,'BS_912002',N'月报修正');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightValue WHERE Form_Name='BS_912002' AND Right_ID=2) INSERT INTO dbo.ST_RightValue(Right_ID,Form_Name,Right_Name) VALUES(2,'BS_912002',N'生成月报');
IF NOT EXISTS(SELECT 1 FROM dbo.ST_RightValue WHERE Form_Name='BS_912003' AND Right_ID=1) INSERT INTO dbo.ST_RightValue(Right_ID,Form_Name,Right_Name) VALUES(1,'BS_912003',N'年报汇总');
UPDATE dbo.ST_RoleRight SET Right_Values='012' WHERE Role_No='Administrators' AND Menu_ID IN (9121,9122) AND ISNULL(Right_Values,'') NOT LIKE '%2%';
UPDATE dbo.ST_RoleRight SET Right_Values='01' WHERE Role_No='Administrators' AND Menu_ID=9123 AND ISNULL(Right_Values,'') NOT LIKE '%1%';
GO

IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9121 AND Right_ID='0')
BEGIN
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9121,'0','attendance:report:daily',NULL,N'BS统计报表：查看考勤日报表');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9121,'1','attendance:report:export',NULL,N'BS统计报表：导出报表');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9121,'2','attendance:report:snapshot',NULL,N'BS统计报表：生成报表快照');
UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9122 AND Right_ID='0')
BEGIN
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9122,'0','attendance:report:month',NULL,N'BS统计报表：查看考勤月报表');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9122,'1','attendance:report:month:adjust',NULL,N'BS统计报表：月报修正（留痕）');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9122,'2','attendance:report:month:calc',NULL,N'BS统计报表：生成月报并更新 LastMonthlyDate');
UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
IF NOT EXISTS(SELECT 1 FROM dbo.BS_RightCodeMap WHERE Menu_ID=9123 AND Right_ID='0')
BEGIN
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9123,'0','attendance:report:year',NULL,N'BS统计报表：查看考勤年报表');
INSERT INTO dbo.BS_RightCodeMap(Menu_ID,Right_ID,Permission_Code,Api_Route,Remark) VALUES(9123,'1','attendance:report:year:total',NULL,N'BS统计报表：按账套集合汇总年表');
UPDATE dbo.BS_SysConfig SET Config_Value=CONVERT(VARCHAR(20),(CASE WHEN ISNUMERIC(Config_Value)=1 THEN CONVERT(INT,Config_Value) ELSE 1 END)+1) WHERE Config_Key='Permission.Version';
END
GO

IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Report.ExportSyncLimit')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Report.ExportSyncLimit','5000',N'报表同步导出阈值（超过转异步作业）');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Report.SnapshotKeep')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Report.SnapshotKeep','20',N'报表快照保留次数（超出仅删文件保留元数据）');
IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='Kq.Monthly.CustomNames')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('Kq.Monthly.CustomNames',N'["记号A上班次数","记号B上班次数","记号C上班次数","记号D上班次数","记号E上班次数","记号F上班次数","记号G上班次数","记号H上班次数","记号I上班次数","记号J上班次数","记号K上班次数","记号L上班次数"]',N'月报记号 A-L 上班次数列显示名称（JSON 数组，空项显示记号X上班次数）');
GO

GO

IF NOT EXISTS(SELECT 1 FROM dbo.BS_SysConfig WHERE Config_Key='KQ.ImportFormat')
INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark) VALUES('KQ.ImportFormat',N'{"mode":"standard","c":"0000000000","t":"HH:MM","d":"YYYYMMDD","j":"00","f":"1/2","selfFormat":"CTDJF","delimiter":",","colCard":1,"colDate":2,"colTime":3,"colDateTime":0,"colMoc":4,"colFlag":0,"defaultMoc":"1","headerSkip":-1,"matchBy":"card","fMode":"ignore","fOn":1,"fOff":2}',N'考勤文件导入默认格式（JSON，存 BS_SysConfig，不写入考勤机 CONFIG）');
GO

/* 考勤月报账期起始日（方案 A）：1=自然月，25=上月25日~本月24日；只新增参数，不改 CS 表结构 */
IF NOT EXISTS(SELECT 1 FROM dbo.BS_KqParamMeta WHERE Param_Code=N'MonthStartDay')
INSERT INTO dbo.BS_KqParamMeta(Param_Code,Display_Name,Param_Group,Value_Type,Min_Value,Max_Value,Options,Default_Value,Is_Visible,Is_Readonly,Sort_No,Help_Text) VALUES(N'MonthStartDay',N'月报账期起始日',N'system',1,1,28,NULL,N'1',1,0,72,N'考勤月报每个账期的起始日（1~28）：1=自然月；25=上月25日至本月24日。账期标签按结束月命名；修改后需按新口径重新生成月报。');
IF NOT EXISTS(SELECT 1 FROM dbo.KQ_SysParam WHERE Param_Code='MonthStartDay')
INSERT INTO dbo.KQ_SysParam(Param_Code,Param_Name,Param_Value) VALUES('MonthStartDay',N'月报账期起始日','1');
GO
