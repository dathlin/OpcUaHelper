// Derived from dathlin/OpcUaHelper 2.2.1 (LGPL-3.0). DAS subscription lifetime changes.
using Opc.Ua;
using Opc.Ua.Client;
using System;
using System.Collections.Generic;
using System.Linq;

namespace OpcUaHelper
{
    public partial class OpcUaClient
    {
        // Retain only the recipe during an outage, never the retired session's subscription.
        private readonly Dictionary<string, SubscriptionPlan> _subscriptions = new Dictionary<string, SubscriptionPlan>();

        private sealed class SubscriptionPlan
        {
            private readonly string _key;
            private readonly string[] _tags;
            private readonly Action<string, MonitoredItem, MonitoredItemNotificationEventArgs> _callback;
            private readonly Action<Subscription> _configure;
            internal volatile Subscription Active;
            internal string Errors { get; private set; }

            private void CheckItems(Subscription sub)
            {
                int failures = 0;
                var samples = new List<string>(3);
                foreach (var item in sub.MonitoredItems)
                {
                    if (item.Created && !ServiceResult.IsBad(item.Status.Error)) continue;
                    if (++failures <= 3)
                        samples.Add(item.DisplayName + " (" + (item.Status.Error?.StatusCode.ToString() ?? "NotCreated") + ")");
                }
                Errors = failures == 0 ? null : failures + " failed: " + string.Join(", ", samples);
            }

            internal void Retry()
            {
                var sub = Active;
                if (sub == null || Errors == null) return;
                // OPC Foundation batches only monitored items that have no server handle.
                try { sub.CreateItems(); }
                finally { CheckItems(sub); }
            }

            internal SubscriptionPlan(string key, string[] tags,
                Action<string, MonitoredItem, MonitoredItemNotificationEventArgs> callback, Action<Subscription> configure)
            {
                _key = key;
                _tags = (string[])tags.Clone();
                _callback = callback;
                _configure = configure;
            }

            internal void Install(ISession session, Func<Subscription, bool> accept = null)
            {
                var sub = new Subscription(session.DefaultSubscription)
                {
                    PublishingEnabled = true,
                    PublishingInterval = 0,
                    KeepAliveCount = ushort.MaxValue,
                    LifetimeCount = 2400,
                    MaxNotificationsPerPublish = ushort.MaxValue,
                    Priority = 100,
                    DisplayName = _key
                };
                try
                {
                    _configure?.Invoke(sub);
                    foreach (string tag in _tags)
                    {
                        var item = new MonitoredItem
                        {
                            StartNodeId = new NodeId(tag),
                            AttributeId = Attributes.Value,
                            DisplayName = tag,
                            SamplingInterval = 100
                        };
                        item.Notification += Notify;
                        sub.AddItem(item);
                    }
                    session.AddSubscription(sub);
                    // Keep the candidate silent until Create and item validation have succeeded.
                    bool publish = sub.PublishingEnabled;
                    sub.PublishingEnabled = false;
                    sub.Create();
                    CheckItems(sub);
                    if (accept != null && !accept(sub))
                        throw new InvalidOperationException(Errors ?? "Subscription validation failed.");
                    Active = sub;
                    if (publish) sub.SetPublishingMode(true);
                }
                catch
                {
                    // Create may throw after AddSubscription attached the object to the session.
                    Active = null;
                    Release(sub);
                    throw;
                }
            }

            private void Notify(MonitoredItem item, MonitoredItemNotificationEventArgs args)
            {
                var sub = Active;
                if (sub != null && ReferenceEquals(item.Subscription, sub))
                    _callback?.Invoke(_key, item, args);
            }

            internal void Remove()
            {
                var sub = Active;
                Active = null;
                if (sub != null) Release(sub);
            }

            private static void Release(Subscription sub)
            {
                try
                {
                    // Delete(true) also resets the local subscription ID when offline.
                    try { sub.Delete(true); }
                    finally { sub.Session?.RemoveSubscription(sub); }
                }
                catch (Exception ex)
                {
                    Utils.LogWarning(ex, "Failed to detach OPC UA subscription {0}.", sub.DisplayName);
                }
                finally { Utils.SilentDispose(sub); }
            }
        }

        private volatile string _subscriptionErrors;

        /// <summary>Bounded failure summary. No per-item scan is needed during normal health checks.</summary>
        public string SubscriptionErrors => _subscriptionErrors;

        private void UpdateSubscriptionErrors()
        {
            _subscriptionErrors = _subscriptions.Values.FirstOrDefault(plan => plan.Errors != null)?.Errors;
        }

        /// <summary>Retry failed items on the current session without replacing healthy items.</summary>
        public void RetryFailedItems()
        {
            _changes.Wait();
            try
            {
                if (m_session == null || _connection == null || _connection.Faulted)
                    throw new ServiceResultException(StatusCodes.BadNotConnected);
                foreach (var plan in _subscriptions.Values) plan.Retry();
            }
            finally
            {
                UpdateSubscriptionErrors();
                _changes.Release();
            }
        }

        /// <summary>Subscribe to a single node.</summary>
        public void AddSubscription(string key, string tag, Action<string, MonitoredItem, MonitoredItemNotificationEventArgs> callback)
            => AddSubscription(key, new[] { tag }, callback, null);

        /// <summary>Subscribe to multiple nodes.</summary>
        public void AddSubscription(string key, string[] tags, Action<string, MonitoredItem, MonitoredItemNotificationEventArgs> callback)
            => AddSubscription(key, tags, callback, null);

        /// <summary>Install the new subscription before retiring the previous one with the same key.</summary>
        public void AddSubscription(string key, string[] tags, Action<string, MonitoredItem, MonitoredItemNotificationEventArgs> callback,
            Action<Subscription> subAction)
            => ReplaceSubscription(key, key, tags, callback, subAction);

        /// <summary>Replace an existing subscription, also when the PLC display key changed.</summary>
        public void ReplaceSubscription(string previousKey, string key, string[] tags,
            Action<string, MonitoredItem, MonitoredItemNotificationEventArgs> callback, Action<Subscription> subAction,
            Func<Subscription, bool> accept = null)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            if (tags == null) throw new ArgumentNullException(nameof(tags));
            _changes.Wait();
            try
            {
                var session = m_session ?? throw new ServiceResultException(StatusCodes.BadNotConnected);
                var next = new SubscriptionPlan(key, tags, callback, subAction);
                // An all-failed update must not retire a working subscription. On recovery
                // keep the plan, even if the server has not made its nodes available yet.
                if (accept == null && _subscriptions.ContainsKey(key))
                    accept = sub => sub.MonitoredItems.Any(item => item.Created && !ServiceResult.IsBad(item.Status.Error));
                next.Install(session, accept);
                _subscriptions.TryGetValue(key, out var previous);
                _subscriptions[key] = next;
                previous?.Remove();
                if (previousKey != null && previousKey != key && _subscriptions.TryGetValue(previousKey, out var renamed))
                {
                    _subscriptions.Remove(previousKey);
                    renamed.Remove();
                }
                UpdateSubscriptionErrors();
            }
            finally { _changes.Release(); }
        }

        /// <summary>Remove an active or pending subscription.</summary>
        public void RemoveSubscription(string key)
        {
            _changes.Wait();
            try
            {
                if (_subscriptions.TryGetValue(key, out var plan))
                {
                    _subscriptions.Remove(key);
                    plan.Remove();
                    UpdateSubscriptionErrors();
                }
            }
            finally { _changes.Release(); }
        }

        /// <summary>Remove all active and pending subscriptions.</summary>
        public void RemoveAllSubscription()
        {
            _changes.Wait();
            try
            {
                foreach (var plan in _subscriptions.Values) plan.Remove();
                _subscriptions.Clear();
                _subscriptionErrors = null;
            }
            finally { _changes.Release(); }
        }
    }
}
