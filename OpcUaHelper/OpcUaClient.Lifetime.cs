// Derived from dathlin/OpcUaHelper 2.2.1 (LGPL-3.0). DAS session lifetime changes.
using Opc.Ua;
using Opc.Ua.Client;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpcUaHelper
{
    public partial class OpcUaClient : IDisposable
    {
        // One owner per ConnectServer call. A late retry cannot reconnect a different endpoint.
        private sealed class Connection
        {
            internal readonly string Url;
            internal readonly CancellationTokenSource Stop = new CancellationTokenSource();
            internal readonly CancellationToken Token;
            internal volatile bool Faulted;
            internal int Recovering;

            internal Connection(string url)
            {
                Url = url;
                Token = Stop.Token;
            }

            internal void Cancel()
            {
                lock (Stop)
                {
                    if (!Token.IsCancellationRequested) Stop.Cancel();
                }
            }
        }

        // Serializes session changes with subscription creation, replacement and removal.
        private readonly SemaphoreSlim _changes = new SemaphoreSlim(1, 1);
        private volatile Connection _connection;
        private volatile ISession m_session;
        private volatile bool _disposed;

        /// <summary>Connect to a server, retiring any prior connection first.</summary>
        public async Task ConnectServer(string serverUrl)
        {
            await _changes.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) throw new ObjectDisposedException(nameof(OpcUaClient));
                CloseConnection();
                var connection = new Connection(serverUrl);
                _connection = connection;
                try
                {
                    await OpenSessionAsync(connection).ConfigureAwait(false);
                }
                catch
                {
                    CloseConnection();
                    throw;
                }
            }
            finally { _changes.Release(); }
            DoConnectComplete(null);
        }

        private async Task OpenSessionAsync(Connection connection)
        {
            var token = connection.Token;
            token.ThrowIfCancellationRequested();
            var description = CoreClientUtils.SelectEndpoint(connection.Url, UseSecurity);
            token.ThrowIfCancellationRequested();
            var endpoint = new ConfiguredEndpoint(null, description, EndpointConfiguration.Create(m_configuration));
            var session = await Opc.Ua.Client.Session.Create(m_configuration, endpoint, false, false,
                string.IsNullOrEmpty(OpcUaName) ? m_configuration.ApplicationName : OpcUaName,
                60000, UserIdentity, new string[0], token).ConfigureAwait(false);
            try
            {
                foreach (var plan in _subscriptions.Values)
                {
                    token.ThrowIfCancellationRequested();
                    plan.Install(session);
                }
                token.ThrowIfCancellationRequested();
                UpdateSubscriptionErrors();
                session.KeepAlive += Session_KeepAlive;
                m_session = session;
            }
            catch
            {
                ReleaseSession(session);
                throw;
            }
        }

        /// <summary>Cancel recovery and release all subscriptions and the current session.</summary>
        public void Disconnect()
        {
            _connection?.Cancel();
            _changes.Wait();
            bool connected;
            try
            {
                connected = _connection != null;
                CloseConnection();
            }
            finally { _changes.Release(); }
            if (connected)
            {
                UpdateStatus(false, DateTime.UtcNow, "Disconnected");
                DoConnectComplete(null);
            }
        }

        /// <summary>Close this client permanently.</summary>
        public void Dispose()
        {
            _disposed = true;
            Disconnect();
            GC.SuppressFinalize(this);
        }

        private void CloseConnection()
        {
            var connection = _connection;
            _connection = null;
            connection?.Cancel();
            ReleaseSession(m_session);
            _subscriptions.Clear();
            _subscriptionErrors = null;
            connection?.Stop.Dispose();
        }

        private void ReleaseSession(ISession session)
        {
            if (session == null) return;
            m_session = null;
            foreach (var plan in _subscriptions.Values) plan.Active = null;
            try
            {
                session.KeepAlive -= Session_KeepAlive;
                session.Close(3000);
            }
            catch (Exception ex)
            {
                Utils.LogWarning(ex, "Failed to close OPC UA session for {0}.", OpcUaName);
            }
            finally
            {
                // Disposes the keep-alive timer and all attached subscriptions even if Close failed.
                Utils.SilentDispose(session);
            }
        }

        private void Session_KeepAlive(ISession session, KeepAliveEventArgs e)
        {
            var connection = _connection;
            if (connection == null || connection.Token.IsCancellationRequested || !ReferenceEquals(session, m_session)) return;
            connection.Faulted = ServiceResult.IsBad(e.Status);
            if (connection.Faulted)
            {
                bool start = TryStartRecovery(connection);
                UpdateStatus(true, e.CurrentTime, "Communication Error ({0})", e.Status);
                if (start) m_ReconnectStarting?.Invoke(this, e);
                return;
            }

            UpdateStatus(false, e.CurrentTime, "Connected [{0}]", session.Endpoint.EndpointUrl);
            m_KeepAliveComplete?.Invoke(this, e);
        }

        private bool TryStartRecovery(Connection connection)
        {
            if (ReconnectPeriod <= 0 || connection.Token.IsCancellationRequested ||
                Interlocked.CompareExchange(ref connection.Recovering, 1, 0) != 0) return false;

            _ = RecoverAsync(connection);
            return true;
        }

        // Bound simultaneous handshakes after a site-wide outage. Waiting clients hold no session lock.
        private static readonly SemaphoreSlim RecoverySlots = new SemaphoreSlim(10, 10);

        private static int RetryDelay(int period, int failures)
        {
            int minimum = failures < 3 ? 0 : failures < 6 ? 30 : failures < 10 ? 60 : 240;
            return Math.Min(Math.Max(period, minimum), int.MaxValue / 1000);
        }

        private async Task RecoverAsync(Connection connection)
        {
            var token = connection.Token;
            try
            {
                int failures = 0;
                while (connection.Faulted && ReconnectPeriod > 0 && !token.IsCancellationRequested)
                {
                    int delay = RetryDelay(ReconnectPeriod, failures);
                    if (delay <= 0) return;
                    await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false);
                    await RecoverySlots.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        await _changes.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            if (token.IsCancellationRequested || !connection.Faulted || ReconnectPeriod <= 0) return;
                            var current = m_session;
                            if (current != null)
                            {
                                try
                                {
                                    // Reactivation keeps the same channel owner and monitored items.
                                    await current.ReconnectAsync(token).ConfigureAwait(false);
                                }
                                catch (Exception ex) when (!token.IsCancellationRequested && IsExpired(current, ex))
                                {
                                    // Never give a replacement the old session's transport channel.
                                    ReleaseSession(current);
                                }
                            }

                            if (m_session == null) await OpenSessionAsync(connection).ConfigureAwait(false);
                            connection.Faulted = false;
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            if (++failures == 1 || failures % 10 == 0)
                                Utils.LogWarning(ex, "OPC UA reconnect failed for {0} ({1} attempts).", OpcUaName, failures);
                            continue;
                        }
                        finally { _changes.Release(); }
                    }
                    finally { RecoverySlots.Release(); }

                    if (!token.IsCancellationRequested)
                    {
                        UpdateStatus(false, DateTime.UtcNow, "Connected [{0}]", connection.Url);
                        m_ReconnectComplete?.Invoke(this, EventArgs.Empty);
                    }
                    return;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Utils.LogWarning(ex, "OPC UA recovery stopped for {0}.", OpcUaName);
            }
            finally
            {
                Interlocked.Exchange(ref connection.Recovering, 0);
                // A new failed heartbeat may have arrived while leaving the successful attempt.
                if (connection.Faulted && !token.IsCancellationRequested) TryStartRecovery(connection);
            }
        }

        private static bool IsExpired(ISession session, Exception failure)
        {
            if (failure is ServiceResultException error &&
                (error.StatusCode == StatusCodes.BadSessionIdInvalid || error.StatusCode == StatusCodes.BadSessionClosed))
                return true;
            return DateTime.UtcNow - session.LastKeepAliveTime >= TimeSpan.FromMilliseconds(session.SessionTimeout);
        }
    }
}
