using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;

namespace AuditFlow.UnitTests.Infrastructure
{
    /// <summary>One command execution captured by <see cref="FakeDatabase"/>.</summary>
    public sealed class ExecutedCommand
    {
        public ExecutedCommand(string kind, string text, IReadOnlyDictionary<string, object?> parameters, DbConnection? connection, DbTransaction? transaction)
        {
            Kind = kind;
            Text = text;
            Parameters = parameters;
            Connection = connection;
            Transaction = transaction;
        }

        public string Kind { get; }
        public string Text { get; }
        public IReadOnlyDictionary<string, object?> Parameters { get; }
        public DbConnection? Connection { get; }
        public DbTransaction? Transaction { get; }

        public override string ToString() => Kind + ": " + Text;
    }

    /// <summary>
    /// Scriptable in-process ADO.NET provider. Records every executed command and answers readers and scalars
    /// through delegates, so SQL stores can be verified without a database server.
    /// </summary>
    public sealed class FakeDatabase
    {
        private readonly object _sync = new object();
        private long _nextIdentity = 1000;

        public List<ExecutedCommand> Commands { get; } = new List<ExecutedCommand>();

        public List<FakeConnection> CreatedConnections { get; } = new List<FakeConnection>();

        /// <summary>Returns the table answered to a reader command; default is an empty table.</summary>
        public Func<FakeCommand, DataTable>? ReaderHandler { get; set; }

        /// <summary>Returns the scalar result; default returns an increasing identity value.</summary>
        public Func<FakeCommand, object?>? ScalarHandler { get; set; }

        /// <summary>Connection factory registered by stores ("each call returns a new, unopened connection").</summary>
        public FakeConnection CreateConnection()
        {
            var conn = new FakeConnection(this);
            lock (_sync) CreatedConnections.Add(conn);
            return conn;
        }

        public IEnumerable<ExecutedCommand> Readers => Commands.Where(c => c.Kind == "reader");

        internal void Record(string kind, FakeCommand command)
        {
            var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (DbParameter p in command.Parameters)
            {
                parameters[p.ParameterName.TrimStart('@')] = p.Value is DBNull ? null : p.Value;
            }
            lock (_sync)
            {
                Commands.Add(new ExecutedCommand(kind, command.CommandText, parameters, command.Connection, command.Transaction));
            }
        }

        internal object? Scalar(FakeCommand command)
        {
            if (ScalarHandler != null) return ScalarHandler(command);
            lock (_sync) return _nextIdentity++;
        }

        /// <summary>
        /// When <c>true</c> (default), set-based header inserts (<c>MERGE ... OUTPUT src.BatchIndex, INSERTED.Id</c>)
        /// are answered with one identity row per source row, before <see cref="ReaderHandler"/> is consulted.
        /// </summary>
        public bool SynthesizeIdentityMaps { get; set; } = true;

        /// <summary>Optional transform of the synthesized identity map (for example to simulate a bad server answer).</summary>
        public Func<DataTable, DataTable>? IdentityMapTransform { get; set; }

        internal DataTable Reader(FakeCommand command)
        {
            if (SynthesizeIdentityMaps && command.CommandText.Contains("OUTPUT src.BatchIndex, INSERTED.Id INTO @Map"))
            {
                var map = new DataTable();
                map.Columns.Add("BatchIndex", typeof(int));
                map.Columns.Add("Id", typeof(long));
                int rows = 0;
                foreach (DbParameter p in command.Parameters)
                {
                    var name = p.ParameterName.TrimStart('@');
                    if (name.StartsWith("TableName", StringComparison.Ordinal) && name.Length > "TableName".Length) rows++;
                }
                lock (_sync)
                {
                    for (int i = 0; i < rows; i++) map.Rows.Add(i, _nextIdentity++);
                }
                return IdentityMapTransform != null ? IdentityMapTransform(map) : map;
            }
            return ReaderHandler?.Invoke(command) ?? new DataTable();
        }
    }

    public sealed class FakeConnection : DbConnection
    {
        private readonly FakeDatabase _database;
        private ConnectionState _state = ConnectionState.Closed;

        public FakeConnection(FakeDatabase database)
        {
            _database = database;
        }

        public FakeDatabase Owner => _database;
        public bool IsDisposed { get; private set; }
        public int OpenCount { get; private set; }
        public int CloseCount { get; private set; }
        public List<FakeTransaction> Transactions { get; } = new List<FakeTransaction>();

        #pragma warning disable CS8765
        public override string ConnectionString { get; set; } = "Server=fake;Database=fake";
        #pragma warning restore CS8765
        public override string DataSource => "fake";
        public override string ServerVersion => "11.0.0000"; // SQL Server 2012
        public override ConnectionState State => _state;
        public override string Database => "fake";

        public override void ChangeDatabase(string databaseName)
        {
        }

        public override void Open()
        {
            if (IsDisposed) throw new ObjectDisposedException(nameof(FakeConnection));
            if (_state == ConnectionState.Open) throw new InvalidOperationException("The connection is already open.");
            _state = ConnectionState.Open;
            OpenCount++;
        }

        public override void Close()
        {
            if (_state != ConnectionState.Closed) CloseCount++;
            _state = ConnectionState.Closed;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            if (_state != ConnectionState.Open) throw new InvalidOperationException("The connection is not open.");
            var tx = new FakeTransaction(this, isolationLevel);
            Transactions.Add(tx);
            return tx;
        }

        protected override DbCommand CreateDbCommand() => new FakeCommand(_database) { Connection = this };

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Close();
                IsDisposed = true;
            }
            base.Dispose(disposing);
        }
    }

    public sealed class FakeTransaction : DbTransaction
    {
        private readonly FakeConnection _connection;

        public FakeTransaction(FakeConnection connection, IsolationLevel isolationLevel = IsolationLevel.ReadCommitted)
        {
            _connection = connection;
            IsolationLevel = isolationLevel;
        }

        public bool Committed { get; private set; }
        public bool RolledBack { get; private set; }
        public bool IsDisposed { get; private set; }

        public override IsolationLevel IsolationLevel { get; }
        protected override DbConnection DbConnection => _connection;

        public override void Commit() => Committed = true;
        public override void Rollback() => RolledBack = true;

        protected override void Dispose(bool disposing)
        {
            if (disposing) IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    public sealed class FakeCommand : DbCommand
    {
        private readonly FakeDatabase _database;
        private readonly FakeParameterCollection _parameters = new FakeParameterCollection();

        public FakeCommand(FakeDatabase database)
        {
            _database = database;
        }

#pragma warning disable CS8765 // Nullability of overridden member
        public override string CommandText { get; set; } = string.Empty;
#pragma warning restore CS8765
        public override int CommandTimeout { get; set; } = 30;
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel()
        {
        }

        public override int ExecuteNonQuery()
        {
            EnsureOpen();
            _database.Record("nonquery", this);
            return 1;
        }

        public override object? ExecuteScalar()
        {
            EnsureOpen();
            _database.Record("scalar", this);
            return _database.Scalar(this);
        }

        public override void Prepare()
        {
        }

        protected override DbParameter CreateDbParameter() => new FakeParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            EnsureOpen();
            _database.Record("reader", this);
            return _database.Reader(this).CreateDataReader();
        }

        private void EnsureOpen()
        {
            if (DbConnection == null || DbConnection.State != ConnectionState.Open)
                throw new InvalidOperationException("Command requires an open connection.");
        }
    }

    public sealed class FakeParameter : DbParameter
    {
        public override DbType DbType { get; set; } = DbType.String;
        public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;
        public override bool IsNullable { get; set; }
#pragma warning disable CS8765
        public override string ParameterName { get; set; } = string.Empty;
        public override string SourceColumn { get; set; } = string.Empty;
#pragma warning restore CS8765
        public override object? Value { get; set; }
        public override bool SourceColumnNullMapping { get; set; }
        public override int Size { get; set; }

        public override void ResetDbType() => DbType = DbType.String;
    }

    public sealed class FakeParameterCollection : DbParameterCollection
    {
        private readonly List<DbParameter> _items = new List<DbParameter>();

        public override int Count => _items.Count;
        public override object SyncRoot => _items;

        public override int Add(object value)
        {
            _items.Add((DbParameter)value);
            return _items.Count - 1;
        }

        public override void AddRange(Array values)
        {
            foreach (var value in values) Add(value!);
        }

        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains((DbParameter)value);
        public override bool Contains(string value) => IndexOf(value) >= 0;
        public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);
        public override IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);

        public override int IndexOf(string parameterName)
        {
            var name = Normalize(parameterName);
            return _items.FindIndex(p => string.Equals(Normalize(p.ParameterName), name, StringComparison.OrdinalIgnoreCase));
        }

        public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);
        public override void Remove(object value) => _items.Remove((DbParameter)value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) => _items.RemoveAt(IndexOf(parameterName));
        protected override DbParameter GetParameter(int index) => _items[index];
        protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;

        protected override void SetParameter(string parameterName, DbParameter value)
        {
            var index = IndexOf(parameterName);
            if (index < 0) _items.Add(value);
            else _items[index] = value;
        }

        private static string Normalize(string? name) => (name ?? string.Empty).TrimStart('@');
    }
}
