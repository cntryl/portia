using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace Cntryl.Portia;

public abstract partial class CassieProjectionStore
{
    sealed class BatchCommand(DbCommand command, ProjectionWriteBatch batch, object owner) : DbCommand
    {
        const string OwnerMessage = "Portia owns the projection command's connection and transaction.";
        int _disposed;

        [AllowNull]
        public override string CommandText
        {
            get => command.CommandText;
            set => command.CommandText = value;
        }

        public override int CommandTimeout
        {
            get => command.CommandTimeout;
            set => command.CommandTimeout = value;
        }

        public override CommandType CommandType
        {
            get => command.CommandType;
            set => command.CommandType = value;
        }

        public override bool DesignTimeVisible
        {
            get => command.DesignTimeVisible;
            set => command.DesignTimeVisible = value;
        }

        public override UpdateRowSource UpdatedRowSource
        {
            get => command.UpdatedRowSource;
            set => command.UpdatedRowSource = value;
        }

        protected override DbConnection? DbConnection
        {
            get => null;
            set => throw new InvalidOperationException(OwnerMessage);
        }

        protected override DbTransaction? DbTransaction
        {
            get => null;
            set => throw new InvalidOperationException(OwnerMessage);
        }

        protected override DbParameterCollection DbParameterCollection => command.Parameters;

        protected override DbParameter CreateDbParameter() => command.CreateParameter();
        public override void Cancel()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            batch.EnsureOpen();
            command.Cancel();
        }

        public override void Prepare() => ActiveCommand().Prepare();

        public override async Task PrepareAsync(CancellationToken cancellationToken = default) =>
            await ActiveCommand().PrepareAsync(cancellationToken).ConfigureAwait(false);

        public override int ExecuteNonQuery() => ActiveCommand().ExecuteNonQuery();

        public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) =>
            await ActiveCommand().ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        public override object? ExecuteScalar() => ActiveCommand().ExecuteScalar();

        public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) =>
            await ActiveCommand().ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            ActiveCommand(behavior).ExecuteReader(behavior);

        protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
            await ActiveCommand(behavior).ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false);

        DbCommand ActiveCommand(CommandBehavior behavior = CommandBehavior.Default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _ = batch.GetState<Session>(owner);

            if ((behavior & CommandBehavior.CloseConnection) != 0)
                throw new InvalidOperationException(OwnerMessage);

            return command;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
                command.Dispose();

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                await command.DisposeAsync().ConfigureAwait(false);

            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
