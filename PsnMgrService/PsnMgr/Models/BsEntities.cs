using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Configuration;
using System.Data.Common;
using System.Data.Entity;
using System.Data.Entity.Core.EntityClient;
using System.Data.SqlClient;

namespace PsnMgr.Models
{
    /*
     * BS 增量对象独立建模说明：
     * 1) CS 既有模型由 EDMX（PsnMgrModel.edmx）生成，改动 EDMX 会波及全部既有实体，
     *    因此 BS_ 表与 ST_ 扩展列改用独立的 Code First 上下文 BsDbContext 映射，
     *    二者指向同一个数据库，互不影响。
     * 2) 只映射必要列：ST_UserInfo / ST_Department 的扩展实体仅包含主键与 BS_ 列，
     *    EF 生成的 UPDATE 也只涉及这些列，不会覆盖 CS 写入的字段。
     * 3) BsDbContext 关闭初始化器，不建表、不迁移，结构与数据由 App_Data/update.sql 维护。
     */

    [Table("BS_RightCodeMap")]
    public class BS_RightCodeMap
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public int ID_KEY { get; set; }

        public int Menu_ID { get; set; }

        [StringLength(1)]
        public string Right_ID { get; set; }

        [StringLength(64)]
        public string Permission_Code { get; set; }

        [StringLength(200)]
        public string Api_Route { get; set; }

        [StringLength(200)]
        public string Remark { get; set; }
    }

    [Table("BS_UserDataScope")]
    public class BS_UserDataScope
    {
        [Key]
        [StringLength(20)]
        public string User_No { get; set; }

        public byte Scope_Type { get; set; }

        public int? Owner_Dept_ID { get; set; }

        [StringLength(200)]
        public string Summary { get; set; }

        public DateTime Update_Time { get; set; }

        [StringLength(20)]
        public string Update_User { get; set; }
    }

    [Table("BS_UserMOCRight")]
    public class BS_UserMOCRight
    {
        [Key]
        [Column(Order = 0)]
        [StringLength(20)]
        public string User_No { get; set; }

        [Key]
        [Column(Order = 1)]
        [StringLength(6)]
        public string MOC_No { get; set; }

        public byte Right_Level { get; set; }

        public DateTime Update_Time { get; set; }
    }

    [Table("BS_UserSubSysRight")]
    public class BS_UserSubSysRight
    {
        [Key]
        [Column(Order = 0)]
        [StringLength(20)]
        public string User_No { get; set; }

        [Key]
        [Column(Order = 1)]
        [StringLength(10)]
        public string System_No { get; set; }

        public bool Is_Allow { get; set; }

        public DateTime Update_Time { get; set; }
    }

    [Table("BS_OperLog")]
    public class BS_OperLog
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public long ID_KEY { get; set; }

        [StringLength(20)]
        public string User_No { get; set; }

        [StringLength(20)]
        public string User_Name { get; set; }

        [Required]
        [StringLength(30)]
        public string Module { get; set; }

        [Required]
        [StringLength(30)]
        public string Action { get; set; }

        [StringLength(100)]
        public string Target { get; set; }

        [StringLength(50)]
        public string Target_Key { get; set; }

        public string Before_Value { get; set; }

        public string After_Value { get; set; }

        [StringLength(45)]
        public string IP { get; set; }

        [StringLength(200)]
        public string User_Agent { get; set; }

        public byte Result { get; set; }

        [StringLength(500)]
        public string Message { get; set; }

        [StringLength(36)]
        public string Trace_ID { get; set; }

        public DateTime Opt_Time { get; set; }
    }

    [Table("BS_LoginLog")]
    public class BS_LoginLog
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public long ID_KEY { get; set; }

        [StringLength(20)]
        public string User_No { get; set; }

        [Required]
        [StringLength(20)]
        public string Login_Type { get; set; }

        public byte Result { get; set; }

        [StringLength(100)]
        public string Fail_Reason { get; set; }

        [StringLength(45)]
        public string IP { get; set; }

        [StringLength(200)]
        public string User_Agent { get; set; }

        public DateTime Login_Time { get; set; }

        public DateTime? Logout_Time { get; set; }

        [StringLength(36)]
        public string Session_ID { get; set; }
    }

    /// <summary>
    /// BS 业务模块开关。只新增表，不对 CS 的 ST_SubSystem / ST_SubSysRight 做任何修改；
    /// Enabled 控制整个业务域是否在 BS 端显示并是否允许调用其接口。
    /// </summary>
    [Table("BS_Module")]
    public class BS_Module
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.None)]
        [StringLength(32)]
        public string Module_Key { get; set; }

        [Required]
        [StringLength(50)]
        public string Module_Name { get; set; }

        [StringLength(10)]
        public string Cs_System_No { get; set; }

        public bool Enabled { get; set; }

        public bool Is_Core { get; set; }

        public int Sort_No { get; set; }

        [StringLength(200)]
        public string Remark { get; set; }

        [StringLength(20)]
        public string Update_User { get; set; }

        public DateTime Update_Time { get; set; }
    }

    [Table("BS_SysConfig")]
    public class BS_SysConfig
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public int Config_ID { get; set; }

        [Required]
        [StringLength(64)]
        public string Config_Key { get; set; }

        [StringLength(500)]
        public string Config_Value { get; set; }

        [StringLength(200)]
        public string Remark { get; set; }

        public DateTime Update_Time { get; set; }
    }

    [Table("BS_PwdHistory")]
    public class BS_PwdHistory
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public long ID_KEY { get; set; }

        [Required]
        [StringLength(20)]
        public string User_No { get; set; }

        [Required]
        [StringLength(200)]
        public string Pwd_Cipher { get; set; }

        public DateTime Create_Time { get; set; }
    }

    [Table("BS_AuthToken")]
    public class BS_AuthToken
    {
        [Key]
        [StringLength(36)]
        public string Token_ID { get; set; }

        [Required]
        [StringLength(20)]
        public string User_No { get; set; }

        [Required]
        [StringLength(128)]
        public string Token_Hash { get; set; }

        public DateTime Expire_Time { get; set; }

        public bool Revoked { get; set; }

        [StringLength(200)]
        public string Client_Info { get; set; }

        public DateTime Create_Time { get; set; }
    }

    /// <summary>ST_UserInfo 的 BS 扩展列视图（只含主键与 BS_ 列）。</summary>
    [Table("ST_UserInfo")]
    public class BS_UserExt
    {
        [Key]
        [StringLength(20)]
        [Column("User_No")]
        public string User_No { get; set; }

        [Column("BS_Dept_ID")]
        public int? BS_Dept_ID { get; set; }

        [Column("BS_Fail_Count")]
        public short? BS_Fail_Count { get; set; }

        [Column("BS_Lock_Until")]
        public DateTime? BS_Lock_Until { get; set; }

        [Column("BS_Pwd_Update_Time")]
        public DateTime? BS_Pwd_Update_Time { get; set; }

        [Column("BS_Last_Login_IP")]
        [StringLength(45)]
        public string BS_Last_Login_IP { get; set; }
    }

    /// <summary>ST_Department 的 BS 扩展列视图（只含主键与 BS_ 列）。</summary>
    [Table("ST_Department")]
    public class BS_DeptExt
    {
        [Key]
        [Column("Dept_ID")]
        [DatabaseGenerated(DatabaseGeneratedOption.None)]
        public int Dept_ID { get; set; }

        [Column("BS_Parent_ID")]
        public int? BS_Parent_ID { get; set; }

        [Column("BS_Level")]
        public byte? BS_Level { get; set; }

        [Column("BS_Sort_No")]
        public int? BS_Sort_No { get; set; }

        [Column("BS_Dept_Type")]
        [StringLength(20)]
        public string BS_Dept_Type { get; set; }
    }

    /// <summary>BS 增量对象上下文：与 CS 主上下文共用同一数据库连接。</summary>
    public class BsDbContext : DbContext
    {
        static BsDbContext()
        {
            // 表结构由 update.sql 维护，禁用 Code First 初始化器
            Database.SetInitializer<BsDbContext>(null);
        }

        public BsDbContext() : base(BuildConnection(), true)
        {
        }

        /// <summary>复用 PsnMgrEntities 的 provider 连接串，避免在 Web.config 重复维护账号密码。</summary>
        private static DbConnection BuildConnection()
        {
            var setting = ConfigurationManager.ConnectionStrings["PsnMgrEntities"];
            if (setting == null)
            {
                throw new InvalidOperationException("缺少连接串 PsnMgrEntities");
            }

            var builder = new EntityConnectionStringBuilder(setting.ConnectionString);
            return new SqlConnection(builder.ProviderConnectionString);
        }

        public virtual DbSet<BS_RightCodeMap> BS_RightCodeMap { get; set; }
        public virtual DbSet<BS_UserDataScope> BS_UserDataScope { get; set; }
        public virtual DbSet<BS_UserMOCRight> BS_UserMOCRight { get; set; }
        public virtual DbSet<BS_UserSubSysRight> BS_UserSubSysRight { get; set; }
        public virtual DbSet<BS_OperLog> BS_OperLog { get; set; }
        public virtual DbSet<BS_LoginLog> BS_LoginLog { get; set; }
        public virtual DbSet<BS_SysConfig> BS_SysConfig { get; set; }
        public virtual DbSet<BS_Module> BS_Module { get; set; }
        public virtual DbSet<BS_PwdHistory> BS_PwdHistory { get; set; }
        public virtual DbSet<BS_AuthToken> BS_AuthToken { get; set; }
        public virtual DbSet<BS_UserExt> BS_UserExt { get; set; }
        public virtual DbSet<BS_DeptExt> BS_DeptExt { get; set; }

        protected override void OnModelCreating(DbModelBuilder modelBuilder)
        {
            modelBuilder.Entity<BS_UserMOCRight>().HasKey(x => new { x.User_No, x.MOC_No });
            modelBuilder.Entity<BS_UserSubSysRight>().HasKey(x => new { x.User_No, x.System_No });

            modelBuilder.Entity<BS_UserExt>().Property(x => x.User_No).HasColumnName("User_No");
            modelBuilder.Entity<BS_DeptExt>().Property(x => x.Dept_ID).HasColumnName("Dept_ID");

            base.OnModelCreating(modelBuilder);
        }
    }
}
