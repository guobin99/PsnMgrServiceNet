using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.Entity.Core.EntityClient;
using System.Data.SqlClient;
using System.Globalization;
using System.Reflection;

namespace PsnMgr.Bs
{
    /// <summary>
    /// 轻量 SQL 访问层：只用参数化 ADO.NET，避免为新增模块改 EDMX 模型
    /// （CS 表结构由 CS 维护，改动模型会波及既有接口；BS_ 表结构由 update.sql 维护）。
    /// 与 NetCore 版保持同名同签名，便于两套后端逻辑对齐。
    /// </summary>
    public sealed class SqlSession : IDisposable
    {
        private readonly SqlConnection _connection;
        private SqlTransaction _transaction;

        public SqlSession(string connectionString)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new InvalidOperationException("未配置数据库连接串");
            _connection = new SqlConnection(connectionString);
            _connection.Open();
        }

        public static SqlParameter P(string name, object value)
        {
            return new SqlParameter(name, value ?? DBNull.Value);
        }

        public void Begin()
        {
            if (_transaction == null) _transaction = _connection.BeginTransaction(IsolationLevel.ReadCommitted);
        }

        public void Commit()
        {
            if (_transaction == null) return;
            _transaction.Commit();
            _transaction.Dispose();
            _transaction = null;
        }

        public void Rollback()
        {
            if (_transaction == null) return;
            try { _transaction.Rollback(); }
            catch { /* 连接已断开时忽略 */ }
            _transaction.Dispose();
            _transaction = null;
        }

        public int Exec(string sql, params SqlParameter[] parameters)
        {
            using (var cmd = Build(sql, parameters))
            {
                return cmd.ExecuteNonQuery();
            }
        }

        public object Scalar(string sql, params SqlParameter[] parameters)
        {
            using (var cmd = Build(sql, parameters))
            {
                var value = cmd.ExecuteScalar();
                return value == null || value == DBNull.Value ? null : value;
            }
        }

        public int ScalarInt(string sql, params SqlParameter[] parameters)
        {
            var value = Scalar(sql, parameters);
            return value == null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        public List<T> Query<T>(string sql, params SqlParameter[] parameters) where T : new()
        {
            var map = ColumnMap<T>.Instance;
            var rows = new List<T>();
            using (var cmd = Build(sql, parameters))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    var item = new T();
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        PropertyInfo property;
                        if (!map.TryGetValue(reader.GetName(i), out property)) continue;
                        var raw = reader.GetValue(i);
                        if (raw == null || raw == DBNull.Value) continue;
                        property.SetValue(item, Coerce(raw, property.PropertyType), null);
                    }
                    rows.Add(item);
                }
            }
            return rows;
        }

        public T QuerySingle<T>(string sql, params SqlParameter[] parameters) where T : new()
        {
            var rows = Query<T>(sql, parameters);
            return rows.Count == 0 ? default(T) : rows[0];
        }

        /// <summary>
        /// 动态列查询：报表接口按存储过程输出列直接投影，列名不固定，无法映射到实体。
        /// 键名保持数据库列名原样，调用方按需读取，避免新增列时改代码。
        /// </summary>
        public List<Dictionary<string, object>> QueryRows(string sql, params SqlParameter[] parameters)
        {
            var rows = new List<Dictionary<string, object>>();
            using (var cmd = Build(sql, parameters))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    var row = new Dictionary<string, object>(reader.FieldCount, StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        var raw = reader.GetValue(i);
                        row[reader.GetName(i)] = raw == null || raw == DBNull.Value ? null : raw;
                    }
                    rows.Add(row);
                }
            }
            return rows;
        }

        /// <summary>动态列查询：仅取第一行，无数据返回 null。</summary>
        public Dictionary<string, object> QuerySingleRow(string sql, params SqlParameter[] parameters)
        {
            var rows = QueryRows(sql, parameters);
            return rows.Count == 0 ? null : rows[0];
        }

        /* ---------- 命名字典参数重载：供两后端共享业务层动态拼接 SQL 使用 ---------- */

        public int Exec(string sql, IDictionary<string, object> parameters)
        {
            using (var cmd = Build(sql, ToSqlParameters(parameters)))
            {
                return cmd.ExecuteNonQuery();
            }
        }

        public object Scalar(string sql, IDictionary<string, object> parameters)
        {
            using (var cmd = Build(sql, ToSqlParameters(parameters)))
            {
                var value = cmd.ExecuteScalar();
                return value == null || value == DBNull.Value ? null : value;
            }
        }

        public int ScalarInt(string sql, IDictionary<string, object> parameters)
        {
            var value = Scalar(sql, parameters);
            return value == null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        public List<Dictionary<string, object>> QueryRows(string sql, IDictionary<string, object> parameters)
        {
            var rows = new List<Dictionary<string, object>>();
            using (var cmd = Build(sql, ToSqlParameters(parameters)))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    var row = new Dictionary<string, object>(reader.FieldCount, StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        var raw = reader.GetValue(i);
                        row[reader.GetName(i)] = raw == null || raw == DBNull.Value ? null : raw;
                    }
                    rows.Add(row);
                }
            }
            return rows;
        }

        private static SqlParameter[] ToSqlParameters(IDictionary<string, object> parameters)
        {
            var list = new List<SqlParameter>();
            if (parameters != null)
            {
                foreach (var kv in parameters)
                    list.Add(new SqlParameter(kv.Key, kv.Value ?? DBNull.Value));
            }
            return list.ToArray();
        }

        private SqlCommand Build(string sql, SqlParameter[] parameters)
        {
            var cmd = _connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 120;
            if (_transaction != null) cmd.Transaction = _transaction;
            // 同一个 SqlParameter 实例不能同时被多个命令的 Parameters 集合持有。
            // 列表接口通常把同一组参数先后传给 COUNT 与分页查询，直接 AddRange 会抛
            // "The SqlParameter is already contained by another SqlParameterCollection"。
            // 这里克隆后加入命令，保持调用方参数可重复使用。
            if (parameters != null && parameters.Length > 0)
            {
                var copies = new SqlParameter[parameters.Length];
                for (var i = 0; i < parameters.Length; i++)
                    copies[i] = (SqlParameter)((ICloneable)parameters[i]).Clone();
                cmd.Parameters.AddRange(copies);
            }
            return cmd;
        }

        private static object Coerce(object raw, Type target)
        {
            var type = Nullable.GetUnderlyingType(target) ?? target;
            if (type.IsInstanceOfType(raw)) return raw;
            if (type == typeof(string)) return Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty;
            if (type == typeof(bool)) return Convert.ToBoolean(raw, CultureInfo.InvariantCulture);
            if (type.IsEnum) return Enum.ToObject(type, raw);
            return Convert.ChangeType(raw, type, CultureInfo.InvariantCulture);
        }

        public void Dispose()
        {
            Rollback();
            _connection.Dispose();
        }

        /// <summary>列名到属性的映射缓存（不区分大小写），列名与属性名一致即可自动绑定。</summary>
        private sealed class ColumnMap<T> : Dictionary<string, PropertyInfo>
        {
            public static readonly ColumnMap<T> Instance = new ColumnMap<T>();

            private ColumnMap() : base(StringComparer.OrdinalIgnoreCase)
            {
                foreach (var property in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!property.CanWrite) continue;
                    this[property.Name] = property;
                }
            }
        }
    }

    public static class SqlAccess
    {
        private static readonly object Sync = new object();
        private static string _connectionString;

        /// <summary>
        /// EDMX 使用 EntityClient 连接串，这里取出其中的 provider connection string
        /// 供纯 ADO.NET 使用，避免再配一份重复的连接串。
        /// </summary>
        public static string ConnectionString
        {
            get
            {
                if (!string.IsNullOrEmpty(_connectionString)) return _connectionString;
                lock (Sync)
                {
                    if (!string.IsNullOrEmpty(_connectionString)) return _connectionString;
                    var setting = ConfigurationManager.ConnectionStrings["PsnMgrEntities"];
                    if (setting == null) throw new InvalidOperationException("缺少 PsnMgrEntities 连接串配置");
                    var raw = setting.ConnectionString ?? string.Empty;
                    try
                    {
                        var builder = new EntityConnectionStringBuilder(raw);
                        _connectionString = builder.ProviderConnectionString;
                    }
                    catch
                    {
                        // 万一配置成的是普通连接串，直接使用
                        _connectionString = raw;
                    }
                    return _connectionString;
                }
            }
        }

        public static SqlSession Open()
        {
            return new SqlSession(ConnectionString);
        }
    }
}
