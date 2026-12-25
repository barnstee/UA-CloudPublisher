namespace Opc.Ua.Cloud.Publisher
{
    using Microsoft.Extensions.Logging;
    using Newtonsoft.Json;
    using Opc.Ua;
    using Opc.Ua.Client;
    using Opc.Ua.Client.ComplexTypes;
    using ReferenceDescriptionCollection = Opc.Ua.ArrayOf<Opc.Ua.ReferenceDescription>;
    using SimpleAttributeOperandCollection = Opc.Ua.ArrayOf<Opc.Ua.SimpleAttributeOperand>;
    using QualifiedNameCollection = Opc.Ua.ArrayOf<Opc.Ua.QualifiedName>;
    using Opc.Ua.Cloud.Publisher.Interfaces;
    using Opc.Ua.Cloud.Publisher.Models;
    using Opc.Ua.Gds.Client;
    using Opc.Ua.Security.Certificates;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Security.Cryptography.X509Certificates;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    public class UAClient : IUAClient
    {
        private const uint WoTAssetConnectionManagement = 31;
        private const uint WoTAssetConnectionManagement_CreateAsset = 32;
        private const uint WoTAssetConnectionManagement_DeleteAsset = 35;

        private readonly IUAApplication _app;
        private readonly ILogger _logger;
        private readonly ILoggerFactory _loggerFactory;

        private IMessageSource _trigger;

        private List<ISession> _sessions = new List<ISession>();
        private object _sessionLock = new object();

        private List<SessionReconnectHandler> _reconnectHandlers = new List<SessionReconnectHandler>();
        private object _reconnectHandlersLock = new object();

        private List<PeriodicPublishing> _periodicPublishingList = new List<PeriodicPublishing>();
        private object _periodicPublishingListLock = new object();

        private Dictionary<string, uint> _missedKeepAlives = new Dictionary<string, uint>();
        private object _missedKeepAlivesLock = new object();

        private Dictionary<string, EndpointDescription> _endpointDescriptionCache = new Dictionary<string, EndpointDescription>();
        private object _endpointDescriptionCacheLock = new object();

        private readonly Dictionary<ISession, ComplexTypeSystem> _complexTypeList = new Dictionary<ISession, ComplexTypeSystem>();

        public UAClient(
            IUAApplication app,
            ILoggerFactory loggerFactory,
            IMessageSource trigger)
        {
            _logger = loggerFactory.CreateLogger("UAClient");
            _loggerFactory = loggerFactory;
            _app = app;
            _trigger = trigger;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await UnpublishAllNodesAsync(false).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Failure while unpublishing all nodes.");
            }
        }

        // Derives all three OPC UA topology counters (sessions, subscriptions, monitored items)
        // from the live session state instead of tracking them via scattered increments/decrements.
        // The previous counter-based approach drifted because keep-alive/reconnect paths removed
        // and re-added sessions without adjusting child tallies (subscriptions survive a reconnect
        // via TransferSubscriptionsOnReconnect = true), and partial failures in create/add paths
        // could leave the counters under- or over-reporting.
        private void RecomputeTopologyCounts()
        {
            int sessionCount = 0;
            int subscriptionCount = 0;
            int monitoredItemCount = 0;

            lock (_sessionLock)
            {
                sessionCount = _sessions.Count;
                foreach (ISession s in _sessions)
                {
                    subscriptionCount += s.SubscriptionCount;
                    foreach (Subscription sub in s.Subscriptions)
                    {
                        monitoredItemCount += (int)sub.MonitoredItemCount;
                    }
                }
            }

            Diagnostics.Singleton.Info.NumberOfOpcSessionsConnected = sessionCount;
            Diagnostics.Singleton.Info.NumberOfOpcSubscriptionsConnected = subscriptionCount;
            Diagnostics.Singleton.Info.NumberOfOpcMonitoredItemsMonitored = monitoredItemCount;
        }

        private async Task<Session> FindSessionAsync(string endpointUrl)
        {
            EndpointDescription selectedEndpoint = null;
            try
            {
                // First, check if the endpoint is already cached
                lock (_endpointDescriptionCacheLock)
                {
                    if (_endpointDescriptionCache.ContainsKey(endpointUrl))
                    {
                        selectedEndpoint = _endpointDescriptionCache[endpointUrl];
                    }
                }

                if (selectedEndpoint == null)
                {
                    // use a discovery client to connect to the server and discover all its endpoints, then pick the one with the highest security
                    selectedEndpoint = await CoreClientUtils.SelectEndpointAsync(_app.UAApplicationInstance.ApplicationConfiguration, endpointUrl, true, _app.Telemetry).ConfigureAwait(false);

                    // add to cache (double-check pattern to handle race conditions)
                    lock (_endpointDescriptionCacheLock)
                    {
                        if (!_endpointDescriptionCache.ContainsKey(endpointUrl))
                        {
                            _endpointDescriptionCache[endpointUrl] = selectedEndpoint;
                        }
                        else
                        {
                            // Another thread added it while we were waiting, use that one instead
                            selectedEndpoint = _endpointDescriptionCache[endpointUrl];
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Cannot reach server on endpoint {endpointUrl}. Please make sure your OPC UA server is running and accessible.", endpointUrl);
                return null;
            }

            if (selectedEndpoint == null)
            {
                // could not get the requested endpoint
                return null;
            }

            // check if there is already a session for the requested endpoint
            lock (_sessionLock)
            {
                ConfiguredEndpoint configuredEndpoint = new ConfiguredEndpoint(
                    null,
                    selectedEndpoint,
                    EndpointConfiguration.Create()
                );

                foreach (Session session in _sessions)
                {
                    if ((session.ConfiguredEndpoint.EndpointUrl == configuredEndpoint.EndpointUrl) ||
                        (session.ConfiguredEndpoint.EndpointUrl.ToString() == endpointUrl))
                    {
                        // return the existing session
                        return session;
                    }
                }
            }

            return null;
        }

        public async Task DisconnectAsync(string endpointUrl)
        {
            Session existingSession = await FindSessionAsync(endpointUrl).ConfigureAwait(false);
            if ((existingSession != null) && (existingSession.SubscriptionCount == 0))
            {
                await existingSession.CloseAsync().ConfigureAwait(false);

                lock (_sessionLock)
                {
                    _sessions.Remove(existingSession);
                }

                if (_complexTypeList.TryGetValue(existingSession, out ComplexTypeSystem cts))
                {
                    _complexTypeList.Remove(existingSession);
                }

                RecomputeTopologyCounts();

                existingSession = null;
            }
        }

        private async Task<ISession> ConnectSessionAsync(string endpointUrl, string username, string password)
        {
            // check if the required session is already available
            ISession existingSession = await FindSessionAsync(endpointUrl).ConfigureAwait(false);
            if (existingSession != null)
            {
                if (existingSession.Connected)
                {
                    return existingSession;
                }
                else
                {
                    await DisconnectAsync(endpointUrl).ConfigureAwait(false);
                }
            }

            EndpointDescription selectedEndpoint = null;
            ITransportWaitingConnection connection = null;
            if (Settings.Instance.UseReverseConnect)
            {
                _logger.LogInformation("Waiting for reverse connection from {0}", endpointUrl);
                connection = await _app.ReverseConnectManager.WaitForConnectionAsync(new Uri(endpointUrl), null, new CancellationTokenSource(30_000).Token).ConfigureAwait(false);
                if (connection == null)
                {
                    throw new ServiceResultException(StatusCodes.BadTimeout, "Waiting for a reverse connection timed out after 30 seconds.");
                }

                selectedEndpoint = await CoreClientUtils.SelectEndpointAsync(_app.UAApplicationInstance.ApplicationConfiguration, connection, true, _app.Telemetry).ConfigureAwait(false);
            }
            else
            {
                selectedEndpoint = await CoreClientUtils.SelectEndpointAsync(_app.UAApplicationInstance.ApplicationConfiguration, endpointUrl, true, _app.Telemetry).ConfigureAwait(false);
            }

            ConfiguredEndpoint configuredEndpoint = new ConfiguredEndpoint(null, selectedEndpoint, EndpointConfiguration.Create(_app.UAApplicationInstance.ApplicationConfiguration));
            _logger.LogInformation("Connecting session on endpoint {endpointUrl}.", configuredEndpoint.EndpointUrl);

            uint timeout = (uint)_app.UAApplicationInstance.ApplicationConfiguration.ClientConfiguration.DefaultSessionTimeout;

            _logger.LogInformation("Creating session for endpoint {endpointUrl} with timeout of {timeout} ms.",
                configuredEndpoint.EndpointUrl,
                timeout);

            UserIdentity userIdentity = null;
            if (username == null)
            {
                userIdentity = new UserIdentity(new AnonymousIdentityToken());
            }
            else
            {
                userIdentity = new UserIdentity(username, Encoding.UTF8.GetBytes(password));
            }

            ISession newSession = null;
            try
            {
                newSession = await new DefaultSessionFactory(_app.Telemetry).CreateAsync(
                    _app.UAApplicationInstance.ApplicationConfiguration,
                    connection,
                    configuredEndpoint,
                    connection == null,
                    false,
                     _app.UAApplicationInstance.ApplicationConfiguration.ApplicationName,
                        timeout,
                        userIdentity,
                        default
                    ).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Session creation to endpoint {endpointUrl} failed. Please verify that the OPC UA server for the specified endpoint is accessible.",
                     configuredEndpoint.EndpointUrl);

                return null;
            }

            _logger.LogInformation("Session successfully created with Id {session}.", newSession.SessionId);
            if (!selectedEndpoint.EndpointUrl.Equals(configuredEndpoint.EndpointUrl.OriginalString, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("The Server has updated the EndpointUrl to {endpointUrl}", selectedEndpoint.EndpointUrl);
            }

            // enable diagnostics
            newSession.ReturnDiagnostics = DiagnosticsMasks.All;

            // register keep alive callback
            newSession.KeepAlive += KeepAliveHandler;

            // enable subscriptions transfer
            newSession.DeleteSubscriptionsOnClose = false;
            newSession.TransferSubscriptionsOnReconnect = true;

            // add the session to our list
            lock (_sessionLock)
            {
                _sessions.Add(newSession);
            }

            RecomputeTopologyCounts();

            // load complex type system
            try
            {
                if (!_complexTypeList.ContainsKey(newSession))
                {
                    _complexTypeList.Add(newSession, new ComplexTypeSystemFactory(_app.Telemetry).Create(newSession));
                }

                await _complexTypeList[newSession].LoadAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load complex type system for session!");
            }

            return newSession;
        }

        public async Task UnpublishAllNodesAsync(bool updatePersistencyFile = true)
        {
            // loop through all sessions
            List<ISession> sessionsToClose;

            lock (_periodicPublishingListLock)
            {
                foreach (PeriodicPublishing heartbeat in _periodicPublishingList)
                {
                    heartbeat.Stop();
                    heartbeat.Dispose();
                }
                _periodicPublishingList.Clear();
            }

            lock (_sessionLock)
            {
                sessionsToClose = [.. _sessions];
                _sessions.Clear();
            }

            foreach (ISession session in sessionsToClose)
            {
                while (session.SubscriptionCount > 0)
                {
                    Subscription subscription = session.Subscriptions.First();
                    while (subscription.MonitoredItemCount > 0)
                    {
                        subscription.RemoveItem(subscription.MonitoredItems.First());
                        await subscription.ApplyChangesAsync().ConfigureAwait(false);
                    }

                    await session.RemoveSubscriptionAsync(subscription).ConfigureAwait(false);
                }

                string endpoint = session.ConfiguredEndpoint.EndpointUrl.AbsoluteUri;
                await session.CloseAsync().ConfigureAwait(false);
                if (_complexTypeList.TryGetValue(session, out ComplexTypeSystem cts))
                {
                    _complexTypeList.Remove(session);
                }

                _logger.LogInformation("Session to endpoint {endpoint} closed successfully.", endpoint);
            }

            if (updatePersistencyFile)
            {
                PersistPublishedNodes();
            }

            RecomputeTopologyCounts();
        }

        private async Task<Subscription> CreateSubscriptionAsync(ISession session, int publishingInterval)
        {
            Subscription subscription = new Subscription(_app.Telemetry, new SubscriptionOptions
            {
                PublishingInterval = publishingInterval,
                KeepAliveCount = 10,
                LifetimeCount = 1000,
                Priority = byte.MaxValue,
                PublishingEnabled = true,
                MinLifetimeInterval = (uint)(session.SessionTimeout * 2), // set lifetime to 2x session timeout to avoid unintentional deletion of subscriptions in case of transient session disconnects
                SequentialPublishing = true // process incoming notifications in order to avoid races with monitored item add/remove ("Publish response contains invalid MonitoredItem" warnings)
            });

            // add needs to happen before create to set the Session property
            session.AddSubscription(subscription);
            await subscription.CreateAsync().ConfigureAwait(false);

            RecomputeTopologyCounts();

            _logger.LogInformation("Created subscription with id {id} on endpoint {endpointUrl}.",
                subscription.Id,
                session.Endpoint.EndpointUrl);

            if (publishingInterval != subscription.PublishingInterval)
            {
                _logger.LogInformation("Publishing interval: requested: {requestedPublishingInterval}; revised: {revisedPublishingInterval}",
                    publishingInterval,
                    subscription.PublishingInterval);
            }

            return subscription;
        }

        private void KeepAliveHandler(ISession session, KeepAliveEventArgs eventArgs)
        {
            if ((eventArgs == null) || (session == null) || (session.ConfiguredEndpoint == null))
            {
                _logger.LogWarning("Keep alive arguments invalid.");
                return;
            }

            try
            {
                string endpoint = session.ConfiguredEndpoint.EndpointUrl.AbsoluteUri;

                // refresh derived diagnostics so any server-side subscription churn
                // (lifetime expiry, server-side deletion) is reflected promptly
                RecomputeTopologyCounts();

                if (ServiceResult.IsGood(eventArgs.Status))
                {
                    // reset keep alives count
                    uint previousCount = 0;
                    lock (_missedKeepAlivesLock)
                    {
                        if (_missedKeepAlives.TryGetValue(endpoint, out uint count) && count != 0)
                        {
                            previousCount = count;
                            _missedKeepAlives[endpoint] = 0;
                        }
                    }

                    if (previousCount > 0)
                    {
                        _logger.LogInformation("Session endpoint: {endpoint} got a keep alive after {missedKeepAlives} {verb} missed.",
                            endpoint,
                            previousCount,
                            previousCount == 1 ? "was" : "were");
                    }

                    return;
                }

                bool validSession = false;
                lock (_sessionLock)
                {
                    for (int i = 0; i < _sessions.Count; i++)
                    {
                        if (ReferenceEquals(session, _sessions[i]))
                        {
                            validSession = true;
                            break;
                        }
                    }
                }

                // ignore callbacks from discarded objects
                if (!validSession)
                {
                    return;
                }

                uint missedCount = 0;
                if (session.Connected)
                {
                    lock (_missedKeepAlivesLock)
                    {
                        if (!_missedKeepAlives.ContainsKey(endpoint))
                        {
                            _missedKeepAlives.Add(endpoint, 0);
                        }

                        _missedKeepAlives[endpoint]++;
                        missedCount = _missedKeepAlives[endpoint];
                    }
                }

                _logger.LogWarning("KeepAlive status: {Status}, Missed KeepAlives: {MissedKeepAlives}, OutstandingRequests: {Outstanding}, DefunctRequests: {Defunct}",
                    eventArgs.Status,
                    missedCount,
                    session.OutstandingRequestCount,
                    session.DefunctRequestCount);

                // check if already reconnecting
                lock (_reconnectHandlersLock)
                {
                    foreach (SessionReconnectHandler handler in _reconnectHandlers)
                    {
                        if (ReferenceEquals(handler.Session, session))
                        {
                            // reconnect already in progress
                            return;
                        }
                    }
                }

                // check if below # missed keep alives threshold
                if (missedCount < Settings.MaxMissedKeepAlives)
                {
                    return;
                }

                _logger.LogWarning("RECONNECTING session {SessionId}...", session.SessionId);

                lock (_sessionLock)
                {
                    _sessions.Remove(session);
                }

                RecomputeTopologyCounts();

                SessionReconnectHandler reconnectHandler = new SessionReconnectHandler(_app.Telemetry);

                lock (_reconnectHandlersLock)
                {
                    _reconnectHandlers.Add(reconnectHandler);
                }

                reconnectHandler.BeginReconnect(session, (int)Settings.ReconnectIntervalMs, ReconnectCompleteHandler);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Exception in keep alive handling for endpoint {endpointUrl}. {message}",
                   session.ConfiguredEndpoint.EndpointUrl,
                   e.Message);
            }
        }

        private void ReconnectCompleteHandler(object sender, EventArgs e)
        {
            // find our reconnect handler
            SessionReconnectHandler reconnectHandler = null;
            lock (_reconnectHandlersLock)
            {
                foreach (SessionReconnectHandler handler in _reconnectHandlers)
                {
                    if (ReferenceEquals(sender, handler))
                    {
                        reconnectHandler = handler;
                        break;
                    }
                }
            }

            // ignore callbacks from discarded objects
            if (reconnectHandler == null || reconnectHandler.Session == null)
            {
                return;
            }

            // update the session
            ISession session = reconnectHandler.Session;
            lock (_sessionLock)
            {
                _sessions.Add(session);
            }

            // Reset the missed keep-alive counter so the next transient failure
            // doesn't immediately trigger another reconnect
            string endpoint = session.ConfiguredEndpoint.EndpointUrl.AbsoluteUri;
            lock (_missedKeepAlivesLock)
            {
                _missedKeepAlives[endpoint] = 0;
            }

            RecomputeTopologyCounts();

            lock (_reconnectHandlersLock)
            {
                _reconnectHandlers.Remove(reconnectHandler);
            }
            reconnectHandler.Dispose();

            _logger.LogInformation("RECONNECTED session {SessionId}!", session.SessionId);
        }

        public async Task<string> ReadNodeAsync(string endpointUrl, string username, string password, string nodeId)
        {
            // find or create the session we need to monitor the node
            ISession session = await ConnectSessionAsync(
                endpointUrl,
                username,
                password
            ).ConfigureAwait(false);

            if (session == null)
            {
                // couldn't create the session
                throw new Exception($"Could not create session for endpoint {endpointUrl}!");
            }

            List<ReadValueId> nodesToRead = new();

            ReadValueId valueId = new()
            {
                NodeId = NodeId.Parse(nodeId),
                AttributeId = Attributes.Value,
                IndexRange = null,
                DataEncoding = QualifiedName.Null
            };
            nodesToRead.Add(valueId);

            // handle complex types (reuse cached type system when available)
            VariableNode node = (VariableNode)await session.ReadNodeAsync(ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(nodeId), session.NamespaceUris)).ConfigureAwait(false);
            if (!_complexTypeList.TryGetValue(session, out ComplexTypeSystem complexTypeSystem))
            {
                complexTypeSystem = new ComplexTypeSystemFactory(_app.Telemetry).Create(session);
                _complexTypeList[session] = complexTypeSystem;
            }
            ExpandedNodeId nodeTypeId = node.DataType;
            await complexTypeSystem.LoadTypeAsync(nodeTypeId).ConfigureAwait(false);

            ArrayOf<ReadValueId> readNodes = nodesToRead.ToArrayOf();
            ReadResponse response = await session.ReadAsync(null, 0, TimestampsToReturn.Both, readNodes, CancellationToken.None).ConfigureAwait(false);

            ClientBase.ValidateResponse(response.Results, readNodes);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, readNodes);

            if (response.Results.Count > 0 && !response.Results[0].WrappedValue.IsNull)
            {
                return response.Results[0].WrappedValue.ToString();
            }

            return string.Empty;
        }

        public async Task<string> PublishNodeAsync(NodePublishingModel nodeToPublish, bool applyChanges = true, CancellationToken cancellationToken = default)
        {
            // find or create the session we need to monitor the node
            ISession session = await ConnectSessionAsync(
                nodeToPublish.EndpointUrl,
                nodeToPublish.Username,
                nodeToPublish.Password
            ).ConfigureAwait(false);

            if (session == null)
            {
                // couldn't create the session
                throw new Exception($"Could not create session for endpoint {nodeToPublish.EndpointUrl}!");
            }

            Subscription opcSubscription = null;
            try
            {
                // check if there is already a subscription with the same publishing interval, which can be used to monitor the node
                int opcPublishingIntervalForNode = (nodeToPublish.OpcPublishingInterval == 0) ? (int)Settings.Instance.DefaultOpcPublishingInterval : nodeToPublish.OpcPublishingInterval;
                foreach (Subscription subscription in session.Subscriptions)
                {
                    if (subscription.PublishingInterval == opcPublishingIntervalForNode)
                    {
                        opcSubscription = subscription;
                        break;
                    }
                }

                // if there was none found, create one
                if (opcSubscription == null)
                {
                    _logger.LogInformation("PublishNode: No matching subscription with publishing interval of {publishingInterval} found, creating a new one.",
                        nodeToPublish.OpcPublishingInterval);

                    opcSubscription = await CreateSubscriptionAsync(session, opcPublishingIntervalForNode).ConfigureAwait(false);
                }

                // resolve all node and namespace references in the select and where clauses
                EventFilter eventFilter = new EventFilter();
                if ((nodeToPublish.Filter != null) && (nodeToPublish.Filter.Count > 0))
                {
                    List<NodeId> ofTypes = new List<NodeId>();
                    foreach (FilterModel filter in nodeToPublish.Filter)
                    {
                        if (!string.IsNullOrEmpty(filter.OfType))
                        {
                            ofTypes.Add(ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(filter.OfType), session.NamespaceUris));
                        }
                    }

                    eventFilter.SelectClauses = await ConstructSelectClausesAsync(session).ConfigureAwait(false);
                    eventFilter.WhereClause = ConstructWhereClause(ofTypes, EventSeverity.Min);
                }

                // if no nodeid was specified, select the server object root
                NodeId resolvedNodeId;
                if (nodeToPublish.ExpandedNodeId.IsNull)
                {
                    _logger.LogWarning("Selecting server root as no expanded node ID specified to publish!");
                    resolvedNodeId = ObjectIds.Server;
                }
                else
                {
                    // generate the resolved NodeId we need for publishing
                    if (nodeToPublish.ExpandedNodeId.ToString().StartsWith("nsu="))
                    {
                        resolvedNodeId = ExpandedNodeId.ToNodeId(nodeToPublish.ExpandedNodeId, session.NamespaceUris);
                    }
                    else
                    {
                        resolvedNodeId = (NodeId)nodeToPublish.ExpandedNodeId;
                    }
                }

                // if it is already published, we unpublish first, then we create a new monitored item
                foreach (MonitoredItem monitoredItem in opcSubscription.MonitoredItems.ToList())
                {
                    if (monitoredItem.ResolvedNodeId == resolvedNodeId)
                    {
                        opcSubscription.RemoveItem(monitoredItem);
                        if (applyChanges)
                        {
                            await opcSubscription.ApplyChangesAsync().ConfigureAwait(false);
                        }
                        RecomputeTopologyCounts();
                    }
                }

                int opcSamplingIntervalForNode = (nodeToPublish.OpcSamplingInterval == 0) ? (int)Settings.Instance.DefaultOpcSamplingInterval : nodeToPublish.OpcSamplingInterval;
                MonitoredItem newMonitoredItem = new MonitoredItem(opcSubscription.DefaultItem)
                {
                    StartNodeId = resolvedNodeId,
                    AttributeId = Attributes.Value,
                    SamplingInterval = opcSamplingIntervalForNode
                };

                if (eventFilter.SelectClauses.Count > 0)
                {
                    // event
                    newMonitoredItem.Notification += _trigger.EventNotificationHandlerAsync;
                    newMonitoredItem.AttributeId = Attributes.EventNotifier;
                    newMonitoredItem.Filter = eventFilter;
                }
                else
                {
                    // data change
                    newMonitoredItem.Notification += _trigger.DataChangedNotificationHandlerAsync;
                }

                // read display name
                newMonitoredItem.DisplayName = string.Empty;
                Ua.Node node = await session.ReadNodeAsync(resolvedNodeId).ConfigureAwait(false);
                if ((node != null) && !node.DisplayName.IsNull)
                {
                    newMonitoredItem.DisplayName = node.DisplayName.Text;
                }

                opcSubscription.AddItem(newMonitoredItem);
                if (applyChanges)
                {
                    await opcSubscription.ApplyChangesAsync().ConfigureAwait(false);
                }
                RecomputeTopologyCounts();

                // create a heartbeat timer, if required
                if (nodeToPublish.HeartbeatInterval > 0)
                {
                    PeriodicPublishing heartbeat = new PeriodicPublishing(
                        (uint)nodeToPublish.HeartbeatInterval,
                        session,
                        resolvedNodeId,
                        newMonitoredItem.DisplayName,
                        _loggerFactory);

                    lock (_periodicPublishingListLock)
                    {
                        _periodicPublishingList.Add(heartbeat);
                    }
                }

                // create a skip first entry, if required
                if (nodeToPublish.SkipFirst)
                {
                    _trigger.SkipFirst[nodeToPublish.ExpandedNodeId.ToString()] = true;
                }

                _logger.LogDebug("PublishNode: Now monitoring OPC UA node {expandedNodeId} on endpoint {endpointUrl}",
                   nodeToPublish.ExpandedNodeId,
                   session.ConfiguredEndpoint.EndpointUrl);

                // update our persistency
                PersistPublishedNodes();

                return "Successfully published node " + nodeToPublish.ExpandedNodeId.ToString();
            }
            catch (ServiceResultException sre)
            {
                if (sre.Result.StatusCode == StatusCodes.BadSessionIdInvalid)
                {
                    _logger.LogError("Session with Id {sessionId} is no longer available on endpoint {endpointUrl}. Cleaning up.",
                        session.SessionId,
                        session.ConfiguredEndpoint.EndpointUrl);
                }
                else if (sre.Result.StatusCode == StatusCodes.BadSubscriptionIdInvalid)
                {
                    _logger.LogError("Subscription with Id {subscription} is no longer available on endpoint {endpointUrl}. Cleaning up.",
                        opcSubscription.Id,
                        session.ConfiguredEndpoint.EndpointUrl);
                }
                else if (sre.Result.StatusCode == StatusCodes.BadNodeIdInvalid || sre.Result.StatusCode == StatusCodes.BadNodeIdUnknown)
                {
                    _logger.LogError("Failed to monitor node {expandedNodeId} on endpoint {endpointUrl}.",
                        nodeToPublish.ExpandedNodeId,
                        session.ConfiguredEndpoint.EndpointUrl);

                    _logger.LogError("OPC UA ServiceResultException is {result}. Please check your UA Cloud Publisher configuration for this node.", sre.Result);
                }
                else
                {
                    _logger.LogError("Unhandled OPC UA ServiceResultException {result} when monitoring node {expandedNodeId} on endpoint {endpointUrl}. Continue.",
                        sre.Result,
                        nodeToPublish.ExpandedNodeId,
                        session.ConfiguredEndpoint.EndpointUrl);
                }

                return sre.Message;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "PublishNode: Exception while trying to add node {expandedNodeId} for monitoring.", nodeToPublish.ExpandedNodeId);
                return e.Message;
            }
        }

        public async Task ApplyPendingSubscriptionChangesAsync()
        {
            // apply all deferred monitored item changes in a single batch per subscription; this avoids the
            // per-item ApplyChanges churn during bulk publishing that leads to "Publish response contains
            // invalid MonitoredItem" warnings and dropped notifications while the client-side handle map is rebuilt
            List<ISession> sessions;
            lock (_sessionLock)
            {
                sessions = _sessions.ToList();
            }

            foreach (ISession session in sessions)
            {
                foreach (Subscription subscription in session.Subscriptions.ToList())
                {
                    try
                    {
                        await subscription.ApplyChangesAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to apply pending changes for subscription {subscriptionId}.", subscription.Id);
                    }
                }
            }

            RecomputeTopologyCounts();
        }

        public async Task UnpublishNodeAsync(NodePublishingModel nodeToUnpublish)
        {
            // find the required session
            Session session = await FindSessionAsync(nodeToUnpublish.EndpointUrl).ConfigureAwait(false);
            if (session == null)
            {
                throw new ArgumentException($"Session for endpoint {nodeToUnpublish.EndpointUrl} no longer exists!");
            }

            // generate the resolved NodeId we need for unpublishing
            NodeId resolvedNodeId;
            if (nodeToUnpublish.ExpandedNodeId.ToString().StartsWith("nsu="))
            {
                resolvedNodeId = ExpandedNodeId.ToNodeId(nodeToUnpublish.ExpandedNodeId, session.NamespaceUris);
            }
            else
            {
                resolvedNodeId = (NodeId)nodeToUnpublish.ExpandedNodeId;
            }

            // loop through all subscriptions of the session
            foreach (Subscription subscription in session.Subscriptions)
            {
                // loop through all monitored items (take a snapshot first so we can safely modify the underlying collection)
                foreach (MonitoredItem monitoredItem in subscription.MonitoredItems.ToList())
                {
                    if (monitoredItem.ResolvedNodeId == resolvedNodeId)
                    {
                        subscription.RemoveItem(monitoredItem);
                        await subscription.ApplyChangesAsync().ConfigureAwait(false);

                        // cleanup empty subscriptions and sessions
                        if (subscription.MonitoredItemCount == 0)
                        {
                            await session.RemoveSubscriptionAsync(subscription).ConfigureAwait(false);
                        }

                        RecomputeTopologyCounts();

                        // update our persistency
                        PersistPublishedNodes();

                        return;
                    }
                }
            }
        }

        public IEnumerable<PublishNodesInterfaceModel> GetPublishedNodes()
        {
            List<PublishNodesInterfaceModel> publisherConfigurationFileEntries = new List<PublishNodesInterfaceModel>();

            try
            {
                // loop through all sessions
                lock (_sessionLock)
                {
                    foreach (ISession session in _sessions)
                    {
                        UserAuthModeEnum authenticationMode = UserAuthModeEnum.Anonymous;
                        string username = null;
                        string password = null;

                        if (session.Identity.TokenType == UserTokenType.UserName)
                        {
                            authenticationMode = UserAuthModeEnum.UsernamePassword;

                            UserNameIdentityTokenHandler token = (UserNameIdentityTokenHandler)session.Identity.TokenHandler;
                            username = token.UserName;
                            password = Encoding.UTF8.GetString(token.DecryptedPassword ?? Array.Empty<byte>());
                        }

                        PublishNodesInterfaceModel publisherConfigurationFileEntry = new PublishNodesInterfaceModel
                        {
                            EndpointUrl = session.ConfiguredEndpoint.EndpointUrl.AbsoluteUri,
                            OpcAuthenticationMode = authenticationMode,
                            UserName = username,
                            Password = password,
                            OpcNodes = new List<VariableModel>(),
                            OpcEvents = new List<EventModel>()
                        };

                        foreach (Subscription subscription in session.Subscriptions)
                        {
                            foreach (MonitoredItem monitoredItem in subscription.MonitoredItems)
                            {
                                if (monitoredItem.Filter != null)
                                {
                                    // event
                                    EventModel publishedEvent = new EventModel()
                                    {
                                        ExpandedNodeId = NodeId.ToExpandedNodeId(monitoredItem.ResolvedNodeId, session.NamespaceUris).ToString(),
                                        Filter = new List<FilterModel>()
                                    };

                                    if (monitoredItem.Filter is EventFilter)
                                    {
                                        EventFilter eventFilter = (EventFilter)monitoredItem.Filter;
                                        if (eventFilter.WhereClause != null)
                                        {
                                            foreach (ContentFilterElement whereClauseElement in eventFilter.WhereClause.Elements)
                                            {
                                                if (whereClauseElement.FilterOperator == FilterOperator.OfType)
                                                {
                                                    foreach (ExtensionObject operand in whereClauseElement.FilterOperands)
                                                    {
                                                        if (operand.TryGetValue(out LiteralOperand literalOperand, session.MessageContext)
                                                            && literalOperand.Value.TryGetValue(out NodeId ofTypeId))
                                                        {
                                                            FilterModel filter = new FilterModel()
                                                            {
                                                                OfType = NodeId.ToExpandedNodeId(ofTypeId, session.NamespaceUris).ToString()
                                                            };

                                                            publishedEvent.Filter.Add(filter);
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }

                                    publisherConfigurationFileEntry.OpcEvents.Add(publishedEvent);
                                }
                                else
                                {
                                    // variable
                                    VariableModel publishedVariable = new VariableModel()
                                    {
                                        Id = NodeId.ToExpandedNodeId(monitoredItem.ResolvedNodeId, session.NamespaceUris).ToString(),
                                        OpcSamplingInterval = monitoredItem.SamplingInterval,
                                        OpcPublishingInterval = subscription.PublishingInterval,
                                        HeartbeatInterval = 0,
                                        SkipFirst = false
                                    };

                                    lock (_periodicPublishingListLock)
                                    {
                                        foreach (PeriodicPublishing heartbeat in _periodicPublishingList)
                                        {
                                            if ((heartbeat.HeartBeatSession == session) && (heartbeat.HeartBeatNodeId == monitoredItem.ResolvedNodeId))
                                            {
                                                publishedVariable.HeartbeatInterval = (int)heartbeat.HeartBeatInterval;
                                                break;
                                            }
                                        }
                                    }

                                    ExpandedNodeId expandedNode = new ExpandedNodeId(monitoredItem.ResolvedNodeId);
                                    if (_trigger.SkipFirst.ContainsKey(expandedNode.ToString()))
                                    {
                                        publishedVariable.SkipFirst = true;
                                    }

                                    publisherConfigurationFileEntry.OpcNodes.Add(publishedVariable);
                                }
                            }
                        }

                        if ((publisherConfigurationFileEntry.OpcEvents.Count > 0) || (publisherConfigurationFileEntry.OpcNodes.Count > 0))
                        {
                            publisherConfigurationFileEntries.Add(publisherConfigurationFileEntry);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Reading configuration file entries failed.");
                return null;
            }

            return publisherConfigurationFileEntries;
        }

        private void PersistPublishedNodes(CancellationToken cancellationToken = default)
        {
            try
            {
                // iterate through all sessions, subscriptions and monitored items and create config file entries
                IEnumerable<PublishNodesInterfaceModel> publisherNodeConfiguration = GetPublishedNodes();

                string settingsDirectory = Path.Combine(Directory.GetCurrentDirectory(), "settings");
                if (!Directory.Exists(settingsDirectory))
                {
                    Directory.CreateDirectory(settingsDirectory);
                }

                // update the persistency file
                File.WriteAllBytes(Path.Combine(settingsDirectory, "persistency.json"), Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(publisherNodeConfiguration, Formatting.Indented)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Update of persistency file failed.");
            }
        }

        public async Task<ReferenceDescriptionCollection> BrowseAsync(string endpointUrl, string username, string password, BrowseDescription nodeToBrowse, bool throwOnError)
        {
            // find or create the session
            ISession session = await ConnectSessionAsync(
                endpointUrl,
                username,
                password
            ).ConfigureAwait(false);

            if (session == null)
            {
                // couldn't create the session
                throw new Exception($"Could not create session for endpoint {endpointUrl}!");
            }

            return await BrowseAsync(session, nodeToBrowse, throwOnError).ConfigureAwait(false);
        }

        private static async Task<ReferenceDescriptionCollection> BrowseAsync(ISession session, BrowseDescription nodeToBrowse, bool throwOnError)
        {
            try
            {
                // start the browse operation.
                (ResponseHeader responseHeader,
                ByteString continuationPoint,
                ReferenceDescriptionCollection referencesList) = await SessionClientExtensions.BrowseAsync(
                    session,
                    null,
                    null,
                    nodeToBrowse.NodeId,
                    0,
                    BrowseDirection.Forward,
                    NodeId.Null,
                    true,
                    nodeToBrowse.NodeClassMask,
                    CancellationToken.None
                    ).ConfigureAwait(false);
                List<ReferenceDescription> accumulatedReferences = referencesList.ToList();

                do
                {
                    // check if all references have been fetched.
                    if (accumulatedReferences.Count == 0 || continuationPoint.IsEmpty)
                    {
                        break;
                    }

                    // continue browse operation.
                    (ResponseHeader responseHeaderNext,
                    ByteString continuationPointNext,
                    ReferenceDescriptionCollection referencesListNext) = await SessionClientExtensions.BrowseNextAsync(
                        session,
                        null,
                        false,
                        continuationPoint,
                        CancellationToken.None
                    ).ConfigureAwait(false);

                    if (referencesListNext.Count > 0)
                    {
                        // append results to the master list
                        accumulatedReferences.AddRange(referencesListNext);
                    }

                    if (continuationPointNext.IsEmpty)
                    {
                        break;
                    }
                    else
                    {
                        continuationPoint = continuationPointNext;
                    }
                }
                while (true);

                // return complete list.
                return accumulatedReferences.ToArrayOf();
            }
            catch (Exception exception)
            {
                if (throwOnError)
                {
                    throw new ServiceResultException(exception, StatusCodes.BadUnexpectedError);
                }

                return default;
            }
        }

        public async Task<List<UANodeInformation>> BrowseVariableNodesResursivelyAsync(string endpointUrl, string username, string password, NodeId? nodeId)
        {
            List<UANodeInformation> results = new();
            NodeId startNodeId = nodeId ?? ObjectIds.ObjectsFolder;

            BrowseDescription nodeToBrowse = new BrowseDescription
            {
                NodeId = startNodeId,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true,
                NodeClassMask = (uint)(NodeClass.Object | NodeClass.Variable),
                ResultMask = (uint)BrowseResultMask.All
            };

            ReferenceDescriptionCollection references = await BrowseAsync(endpointUrl, username, password, nodeToBrowse, true).ConfigureAwait(false);

            List<string> processedReferences = new();
            foreach (ReferenceDescription nodeReference in references.ToArray())
            {
                UANodeInformation nodeInfo = new()
                {
                    DisplayName = nodeReference.DisplayName.Text,
                    Type = nodeReference.NodeClass.ToString()
                };

                try
                {
                    // find or create the session
                    ISession session = await ConnectSessionAsync(
                        endpointUrl,
                        username,
                        password
                    ).ConfigureAwait(false);

                    if (session == null)
                    {
                        // couldn't create the session
                        throw new Exception($"Could not create session for endpoint {endpointUrl}!");
                    }

                    nodeInfo.ApplicationUri = session.ServerUris.ToArray()[0];
                    nodeInfo.Endpoint = session.Endpoint.EndpointUrl;

                    if (startNodeId.NamespaceIndex == 0)
                    {
                        nodeInfo.Parent = "nsu=http://opcfoundation.org/UA;" + startNodeId.ToString();
                    }
                    else
                    {
                        nodeInfo.Parent = NodeId.ToExpandedNodeId(ExpandedNodeId.ToNodeId(startNodeId, session.NamespaceUris), session.NamespaceUris).ToString();
                    }

                    if (nodeReference.NodeId.NamespaceIndex == 0)
                    {
                        nodeInfo.ExpandedNodeId = "nsu=http://opcfoundation.org/UA;" + nodeReference.NodeId.ToString();
                    }
                    else
                    {
                        nodeInfo.ExpandedNodeId = NodeId.ToExpandedNodeId(ExpandedNodeId.ToNodeId(nodeReference.NodeId, session.NamespaceUris), session.NamespaceUris).ToString();
                    }

                    if (nodeReference.NodeClass == NodeClass.Variable)
                    {
                        NodeId resolvedNodeId = ExpandedNodeId.ToNodeId(nodeReference.NodeId, session.NamespaceUris);
                        nodeInfo.NodeId = resolvedNodeId;

                        try
                        {
                            nodeInfo.VariableNode = (VariableNode)await session.ReadNodeAsync(resolvedNodeId).ConfigureAwait(false);

                            // resolve the DataType to its built-in base type via the type tree; this stays resolvable even
                            // for newer/unknown standard DataTypes and does not require the value to be readable
                            if ((nodeInfo.VariableNode != null) && !nodeInfo.VariableNode.DataType.IsNull)
                            {
                                BuiltInType baseType = TypeInfo.GetBuiltInType(nodeInfo.VariableNode.DataType, session.TypeTree);
                                if ((baseType != BuiltInType.Null) && (baseType != BuiltInType.Variant))
                                {
                                    nodeInfo.VariableDataTypeId = new NodeId((uint)baseType);
                                }
                            }
                        }
                        catch (Exception)
                        {
                            // do nothing
                        }

                        try
                        {
                            DataValue value = await session.ReadValueAsync(resolvedNodeId).ConfigureAwait(false);
                            if (!value.WrappedValue.IsNull)
                            {
                                nodeInfo.VariableCurrentValue = value.ToString();
                                nodeInfo.VariableType = value.WrappedValue.TypeInfo.ToString();

                                // fall back to the value's built-in type if the DataType could not be resolved above
                                if (nodeInfo.VariableDataTypeId.IsNull)
                                {
                                    BuiltInType builtInType = value.WrappedValue.TypeInfo.BuiltInType;
                                    if ((builtInType != BuiltInType.Null) && (builtInType != BuiltInType.Variant))
                                    {
                                        nodeInfo.VariableDataTypeId = new NodeId((uint)builtInType);
                                    }
                                }

                                if (StatusCode.IsGood(value.StatusCode))
                                {
                                    nodeInfo.VariableValue = value.WrappedValue;
                                }
                            }
                        }
                        catch (Exception)
                        {
                            // do nothing
                        }
                    }

                    List<UANodeInformation> childReferences = await BrowseVariableNodesResursivelyAsync(endpointUrl, username, password, ExpandedNodeId.ToNodeId(nodeReference.NodeId, session.NamespaceUris)).ConfigureAwait(false);

                    nodeInfo.References = new string[childReferences.Count];
                    for (int i = 0; i < childReferences.Count; i++)
                    {
                        nodeInfo.References[i] = childReferences[i].ExpandedNodeId.ToString();
                    }

                    results.AddRange(childReferences);
                }
                catch (Exception)
                {
                    // skip this node
                    continue;
                }

                processedReferences.Add(nodeReference.NodeId.ToString());
                results.Add(nodeInfo);
            }

            return results;
        }

        public async Task<ISystemContext> GetSystemContextAsync(string endpointUrl, string username, string password)
        {
            ISession session = await ConnectSessionAsync(endpointUrl, username, password).ConfigureAwait(false);
            if (session == null)
            {
                throw new Exception($"Could not create session for endpoint {endpointUrl}!");
            }

            // build a context that carries the session's live namespace table so the namespace indices used by the
            // exported NodeIds (resolved against session.NamespaceUris) map to the correct namespace URIs on export,
            // keeping the custom DataType namespaces intact
            return new SystemContext(null)
            {
                NamespaceUris = session.NamespaceUris,
                ServerUris = session.ServerUris,
                EncodeableFactory = session.Factory,
                TypeTable = session.TypeTree
            };
        }

        public async Task<string[]> GetNamespaceUrisAsync(string endpointUrl, string username, string password)
        {
            ISession session = await ConnectSessionAsync(endpointUrl, username, password).ConfigureAwait(false);
            if (session == null)
            {
                throw new Exception($"Could not create session for endpoint {endpointUrl}!");
            }

            List<string> namespaceUris = new();

            // skip index 0 (the base OPC UA namespace); expose the server's own and companion namespaces for selection
            for (int i = 1; i < session.NamespaceUris.Count; i++)
            {
                string namespaceUri = session.NamespaceUris.GetString((uint)i);
                if (!string.IsNullOrEmpty(namespaceUri) && !namespaceUris.Contains(namespaceUri))
                {
                    namespaceUris.Add(namespaceUri);
                }
            }

            return namespaceUris.ToArray();
        }

        public async Task<Dictionary<string, DateTime>> GetNamespacePublicationDatesAsync(string endpointUrl, string username, string password)
        {
            ISession session = await ConnectSessionAsync(endpointUrl, username, password).ConfigureAwait(false);
            if (session == null)
            {
                throw new Exception($"Could not create session for endpoint {endpointUrl}!");
            }

            Dictionary<string, DateTime> publicationDates = new();

            try
            {
                // the Server.Namespaces object holds one NamespaceMetadataType object per namespace
                (_, _, ReferenceDescriptionCollection metadataObjects) = await session.BrowseAsync(
                    null,
                    null,
                    ObjectIds.Server_Namespaces,
                    0,
                    BrowseDirection.Forward,
                    ReferenceTypeIds.HasComponent,
                    true,
                    (uint)NodeClass.Object).ConfigureAwait(false);

                if (metadataObjects.Count == 0)
                {
                    return publicationDates;
                }

                foreach (ReferenceDescription metadataObject in metadataObjects.ToArray())
                {
                    NodeId metadataNodeId = ExpandedNodeId.ToNodeId(metadataObject.NodeId, session.NamespaceUris);
                    if (metadataNodeId.IsNull)
                    {
                        continue;
                    }

                    // read the NamespaceUri and NamespacePublicationDate properties of this metadata object
                    (_, _, ReferenceDescriptionCollection properties) = await session.BrowseAsync(
                        null,
                        null,
                        metadataNodeId,
                        0,
                        BrowseDirection.Forward,
                        ReferenceTypeIds.HasProperty,
                        true,
                        (uint)NodeClass.Variable).ConfigureAwait(false);

                    if (properties.Count == 0)
                    {
                        continue;
                    }

                    NodeId uriPropertyId = NodeId.Null;
                    NodeId datePropertyId = NodeId.Null;

                    foreach (ReferenceDescription property in properties)
                    {
                        if (property.BrowseName.Name == BrowseNames.NamespaceUri)
                        {
                            uriPropertyId = ExpandedNodeId.ToNodeId(property.NodeId, session.NamespaceUris);
                        }
                        else if (property.BrowseName.Name == BrowseNames.NamespacePublicationDate)
                        {
                            datePropertyId = ExpandedNodeId.ToNodeId(property.NodeId, session.NamespaceUris);
                        }
                    }

                    if (uriPropertyId.IsNull || datePropertyId.IsNull)
                    {
                        continue;
                    }

                    try
                    {
                        DataValue uriValue = await session.ReadValueAsync(uriPropertyId).ConfigureAwait(false);
                        DataValue dateValue = await session.ReadValueAsync(datePropertyId).ConfigureAwait(false);

                        if (uriValue.WrappedValue.TryGetValue(out string namespaceUri) && !string.IsNullOrEmpty(namespaceUri)
                            && dateValue.WrappedValue.TryGetValue(out DateTimeUtc publicationDate))
                        {
                            publicationDates[namespaceUri] = publicationDate.ToDateTime();
                        }
                    }
                    catch (Exception)
                    {
                        // skip this namespace if its metadata cannot be read
                    }
                }
            }
            catch (Exception)
            {
                // the server does not expose namespace metadata
            }

            return publicationDates;
        }

        public async Task<List<NodeState>> CollectDataTypeDefinitionsAsync(string endpointUrl, string username, string password, IEnumerable<NodeId> dataTypeIds)
        {
            ISession session = await ConnectSessionAsync(endpointUrl, username, password).ConfigureAwait(false);
            if (session == null)
            {
                throw new Exception($"Could not create session for endpoint {endpointUrl}!");
            }

            Dictionary<NodeId, NodeState> collected = new();

            foreach (NodeId dataTypeId in dataTypeIds)
            {
                await CollectDataTypeAsync(session, dataTypeId, collected).ConfigureAwait(false);
            }

            return collected.Values.ToList();
        }

        private async Task CollectDataTypeAsync(ISession session, NodeId dataTypeId, Dictionary<NodeId, NodeState> collected)
        {
            // standard OPC UA DataTypes (namespace 0) are already known to importers and must not be redefined
            if (dataTypeId.IsNull || (dataTypeId.NamespaceIndex == 0) || collected.ContainsKey(dataTypeId))
            {
                return;
            }

            DataTypeNode node;
            try
            {
                node = (DataTypeNode)await session.ReadNodeAsync(dataTypeId).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            if (node == null)
            {
                return;
            }

            DataTypeState state = new()
            {
                NodeId = dataTypeId,
                BrowseName = node.BrowseName,
                DisplayName = node.DisplayName,
                Description = node.Description,
                IsAbstract = node.IsAbstract,
                WriteMask = (AttributeWriteMask)node.WriteMask,
                UserWriteMask = (AttributeWriteMask)node.UserWriteMask
            };

            if (node.DataTypeDefinition.TryGetValue(out DataTypeDefinition definition, session.MessageContext))
            {
                state.DataTypeDefinition = node.DataTypeDefinition;
            }

            collected.Add(dataTypeId, state);

            // include the supertype chain so the DataType hierarchy remains intact
            NodeId superTypeId = await GetSuperTypeAsync(session, dataTypeId).ConfigureAwait(false);
            if (!superTypeId.IsNull)
            {
                state.SuperTypeId = superTypeId;
                await CollectDataTypeAsync(session, superTypeId, collected).ConfigureAwait(false);
            }

            // include any custom DataTypes referenced by structure fields
            if ((definition is StructureDefinition structureDefinition) && (structureDefinition.Fields != null))
            {
                foreach (StructureField field in structureDefinition.Fields.ToArray())
                {
                    await CollectDataTypeAsync(session, field.DataType, collected).ConfigureAwait(false);
                }
            }

            // include the DataType's encoding nodes (e.g. Default Binary) so structures can be decoded by importers
            await CollectDataTypeEncodingsAsync(session, dataTypeId, state, collected).ConfigureAwait(false);
        }

        private static async Task CollectDataTypeEncodingsAsync(ISession session, NodeId dataTypeId, DataTypeState dataTypeState, Dictionary<NodeId, NodeState> collected)
        {
            try
            {
                (_, _, ReferenceDescriptionCollection encodings) = await session.BrowseAsync(
                    null,
                    null,
                    dataTypeId,
                    0,
                    BrowseDirection.Forward,
                    ReferenceTypeIds.HasEncoding,
                    true,
                    (uint)NodeClass.Object).ConfigureAwait(false);

                if (encodings.Count == 0)
                {
                    return;
                }

                foreach (ReferenceDescription encoding in encodings)
                {
                    NodeId encodingNodeId = ExpandedNodeId.ToNodeId(encoding.NodeId, session.NamespaceUris);
                    if (encodingNodeId.IsNull || (encodingNodeId.NamespaceIndex == 0) || collected.ContainsKey(encodingNodeId))
                    {
                        continue;
                    }

                    BaseObjectState encodingState = new(null)
                    {
                        NodeId = encodingNodeId,
                        BrowseName = encoding.BrowseName,
                        DisplayName = encoding.DisplayName,
                        TypeDefinitionId = ObjectTypeIds.DataTypeEncodingType
                    };

                    // keep the HasEncoding relationship intact in both directions
                    encodingState.AddReference(ReferenceTypeIds.HasEncoding, true, new ExpandedNodeId(dataTypeId));
                    dataTypeState.AddReference(ReferenceTypeIds.HasEncoding, false, new ExpandedNodeId(encodingNodeId));

                    collected.Add(encodingNodeId, encodingState);
                }
            }
            catch (Exception)
            {
                // no encodings available
            }
        }

        private static async Task<NodeId> GetSuperTypeAsync(ISession session, NodeId typeId)
        {
            try
            {
                (_, _, ReferenceDescriptionCollection references) = await session.BrowseAsync(
                    null,
                    null,
                    typeId,
                    1,
                    BrowseDirection.Inverse,
                    ReferenceTypeIds.HasSubtype,
                    true,
                    (uint)NodeClass.DataType).ConfigureAwait(false);

                if (references.Count > 0)
                {
                    return ExpandedNodeId.ToNodeId(references[0].NodeId, session.NamespaceUris);
                }
            }
            catch (Exception)
            {
                // no supertype available
            }

            return NodeId.Null;
        }

        public async Task GDSServerPushAsync(string endpointURL, string adminUsername, string adminPassword)
        {
            try
            {
                ServerPushConfigurationClient serverPushClient = new(_app.UAApplicationInstance.ApplicationConfiguration);

                // use environment variables if nothing else was specified
                if (string.IsNullOrEmpty(adminUsername))
                {
                    adminUsername = Environment.GetEnvironmentVariable("OPCUA_USERNAME");
                }

                if (string.IsNullOrEmpty(adminPassword))
                {
                    adminPassword = Environment.GetEnvironmentVariable("OPCUA_PASSWORD");
                }

                serverPushClient.AdminCredentials = new UserIdentity(adminUsername, Encoding.UTF8.GetBytes(adminPassword ?? string.Empty));

                await serverPushClient.ConnectAsync(endpointURL).ConfigureAwait(false);

                // When regeneratePrivateKey is true, OPC UA Part 12 requires a nonce of at least 32 random bytes
                // (used as additional entropy for the new key).
                byte[] nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

                // Push the trust list FIRST, before touching the server's certificate. This mirrors the
                // canonical order in the SDK's own push test (PushTest.cs: UpdateTrustList is [Order(300)],
                // CreateSigningRequest [Order(4xx)], UpdateCertificate [Order(5xx)], ApplyChanges [Order(700)]).
                //
                // Ordering matters because every ServerPushConfigurationClient operation wraps its work in
                // ElevatePermissionsAsync()/RevertPermissionsAsync(): the session is re-activated with
                // AdminCredentials and then reverted to the previous (anonymous) identity after each call.
                // Re-activation sends a UserNameIdentityToken encrypted with the server's public key taken
                // from the session's endpoint description. Once UpdateCertificate has replaced the server's
                // key pair (we request regeneratePrivateKey below), that cached key is stale, so the server
                // can no longer decrypt the token and the next elevated call fails with BadUserAccessDenied.
                // Doing the trust list first avoids re-elevating after the server's key has changed.
                TrustListDataType trustList = await GetTrustListsAsync().ConfigureAwait(false);

                bool trustListApplyRequired = await serverPushClient.UpdateTrustListAsync(trustList).ConfigureAwait(false);

                // Servers (e.g. UA stack V2.0) only stage the new trust list; it does not become active until
                // ApplyChanges is called. UpdateCertificate validates the new certificate's chain against the
                // ACTIVE trust/issuer stores, so without applying here our CA is unknown to the server and
                // UpdateCertificate fails with BadCertificateChainIncomplete (PartialChain).
                if (trustListApplyRequired)
                {
                    await serverPushClient.ApplyChangesAsync().ConfigureAwait(false);
                }

                // Ask the server to regenerate its private key (true) instead of reusing the existing one.
                // Reusing an existing sub-2048-bit server key produces a re-issued certificate that modern
                // OPC UA servers reject during UpdateCertificate with BadCertificatePolicyCheckFailed
                // ("doesn't meet minimum key length requirement"); regenerating yields a compliant key size.
                byte[] certificateRequest = (await serverPushClient.CreateSigningRequestAsync(
                    NodeId.Null,
                    serverPushClient.ApplicationCertificateType,
                    string.Empty,
                    true,
                    nonce.ToByteString()).ConfigureAwait(false)).ToArray();

                Certificate certificate = ProcessSigningRequest(
                    serverPushClient.Session.ServerUris.ToArray()[0],
                    // default the SAN DNS/IP entry to the host we connect to, so clients don't hit
                    // "domain is not listed in the server certificate"; CSR-provided names take precedence
                    [new Uri(endpointURL).Host],
                    certificateRequest);

                // store the new server certificate in our own trust list so we keep trusting the server
                await _app.UAApplicationInstance.AddOwnCertificateToTrustedStoreAsync(certificate, CancellationToken.None).ConfigureAwait(false);

                ArrayOf<ByteString> issuerCertificates = [_app.IssuerCert.Export(X509ContentType.Cert).ToByteString()];
                bool updateSucceeded = await serverPushClient.UpdateCertificateAsync(
                    NodeId.Null,
                    serverPushClient.ApplicationCertificateType,
                    certificate.Export(X509ContentType.Cert).ToByteString(),
                    string.Empty,
                    Array.Empty<byte>().ToByteString(),
                    issuerCertificates).ConfigureAwait(false);

                // ApplyChanges is only required (and only valid) when the certificate actually changed;
                // the SDK's push test calls it exclusively when UpdateCertificate returned true
                if (updateSucceeded)
                {
                    await serverPushClient.ApplyChangesAsync().ConfigureAwait(false);
                }

                await serverPushClient.DisconnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GDS server push failed with: " + ex.Message);
                throw;
            }
        }

        private Certificate ProcessSigningRequest(string applicationUri, string[] domainNames, byte[] certificateRequest)
        {
            try
            {
                var pkcs10CertificationRequest = new Org.BouncyCastle.Pkcs.Pkcs10CertificationRequest(certificateRequest);

                if (!pkcs10CertificationRequest.Verify())
                {
                    throw new ServiceResultException(Ua.StatusCodes.BadInvalidArgument, "CSR signature invalid.");
                }

                var info = pkcs10CertificationRequest.GetCertificationRequestInfo();
                var altNameExtension = GetAltNameExtensionFromCSRInfo(info);
                if (altNameExtension != null)
                {
                    if (altNameExtension.Uris.Count > 0)
                    {
                        if (!altNameExtension.Uris.Contains(applicationUri))
                        {
                            var applicationUriMissing = new StringBuilder();
                            applicationUriMissing.AppendLine("Expected AltNameExtension (ApplicationUri):");
                            applicationUriMissing.AppendLine(applicationUri);
                            applicationUriMissing.AppendLine("CSR AltNameExtensions found:");
                            foreach (string uri in altNameExtension.Uris)
                            {
                                applicationUriMissing.AppendLine(uri);
                            }
                            throw new ServiceResultException(Ua.StatusCodes.BadCertificateUriInvalid,
                                applicationUriMissing.ToString());
                        }
                    }

                    if (altNameExtension.IPAddresses.Count > 0 || altNameExtension.DomainNames.Count > 0)
                    {
                        // merge CSR-provided names with the caller-supplied ones (e.g. the endpoint host we
                        // connect to) instead of replacing them; otherwise clients connecting via that host get
                        // "domain is not listed in the server certificate"
                        var domainNameList = new List<string>();
                        domainNameList.AddRange(altNameExtension.DomainNames);
                        domainNameList.AddRange(altNameExtension.IPAddresses);
                        if (domainNames != null)
                        {
                            domainNameList.AddRange(domainNames);
                        }
                        domainNames = domainNameList.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    }
                }

                return CertificateBuilder.Create(new X500DistinguishedName(info.Subject.GetEncoded()))
                    .AddExtension(new X509SubjectAltNameExtension(applicationUri, domainNames))
                    .SetNotBefore(DateTime.Today.AddDays(-1))
                    .SetLifeTime(12)
                    .SetHashAlgorithm(X509Utils.GetRSAHashAlgorithmName(2048))
                    .SetIssuer(_app.IssuerCert)
                    .SetRSAPublicKey(info.SubjectPublicKeyInfo.GetEncoded())
                    .CreateForRSA();
            }
            catch (Exception ex)
            {
                if (ex is ServiceResultException)
                {
                    throw;
                }
                throw new ServiceResultException(Ua.StatusCodes.BadInvalidArgument, ex.Message);
            }
        }

        private X509SubjectAltNameExtension GetAltNameExtensionFromCSRInfo(Org.BouncyCastle.Asn1.Pkcs.CertificationRequestInfo info)
        {
            try
            {
                for (int i = 0; i < info.Attributes.Count; i++)
                {
                    var sequence = Org.BouncyCastle.Asn1.Asn1Sequence.GetInstance(info.Attributes[i].ToAsn1Object());
                    var oid = Org.BouncyCastle.Asn1.DerObjectIdentifier.GetInstance(sequence[0].ToAsn1Object());

                    if (oid.Equals(Org.BouncyCastle.Asn1.Pkcs.PkcsObjectIdentifiers.Pkcs9AtExtensionRequest))
                    {
                        var extensionInstance = Org.BouncyCastle.Asn1.DerSet.GetInstance(sequence[1]);
                        var extensionSequence = Org.BouncyCastle.Asn1.Asn1Sequence.GetInstance(extensionInstance[0]);
                        var extensions = Org.BouncyCastle.Asn1.X509.X509Extensions.GetInstance(extensionSequence);
                        Org.BouncyCastle.Asn1.X509.X509Extension extension = extensions.GetExtension(Org.BouncyCastle.Asn1.X509.X509Extensions.SubjectAlternativeName);
                        var asnEncodedAltNameExtension = new System.Security.Cryptography.AsnEncodedData(Org.BouncyCastle.Asn1.X509.X509Extensions.SubjectAlternativeName.ToString(), extension.Value.GetOctets());
                        var altNameExtension = new X509SubjectAltNameExtension(asnEncodedAltNameExtension, extension.IsCritical);
                        return altNameExtension;
                    }
                }
            }
            catch (Exception)
            {
                throw new ServiceResultException(Ua.StatusCodes.BadInvalidArgument, "CSR altNameExtension invalid.");
            }
            return null;
        }

        private async Task<TrustListDataType> GetTrustListsAsync()
        {
            List<ByteString> trusted = new();
            List<ByteString> trustedCrls = new();
            List<ByteString> issuers = new();
            List<ByteString> issuersCrls = new();

            // Track thumbprints so the same certificate is never sent twice. The server applies the pushed
            // list via TrustList.UpdateStoreCertificatesAsync(), which removes only ONE matching entry per
            // certificate already present in its store and then blindly Add()s whatever is left over. A
            // duplicate therefore ends up calling DirectoryCertificateStore.AddAsync() for a certificate that
            // is already there, which throws ArgumentException ("A certificate with the same thumbprint is
            // already in the store"). For the trusted store that exception is swallowed into result=false,
            // which makes CloseAndUpdate return BadCertificateInvalid and fails the whole trust list update.
            HashSet<string> trustedThumbprints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            CertificateTrustList ownTrustList = _app.UAApplicationInstance.ApplicationConfiguration.SecurityConfiguration.TrustedPeerCertificates;
            foreach (var cert in await ownTrustList.GetCertificatesAsync(_app.Telemetry).ConfigureAwait(false))
            {
                if (trustedThumbprints.Add(cert.Thumbprint))
                {
                    trusted.Add(cert.RawData.ToByteString());
                }
            }

            // Publish our CA as a trust ANCHOR, not just as chain material. Per
            // OPC 10000-12 7.8.2.8 TrustedCertificates holds "ApplicationInstance and CA
            // Certificates which are trusted" while IssuerCertificates only holds CAs
            // "necessary to validate Certificates". Adding the CA here means every server
            // we push to trusts any certificate this CA has signed - including the
            // certificates we issue to its peers later in the same run. Without it, a
            // server pushed early only ever sees a snapshot of our trust list and rejects
            // peers that are re-issued after it (BadCertificateUntrusted), which breaks
            // communication. Note our CA may already be in the trusted peer store, hence the guard.
            byte[] issuerCertBytes = _app.IssuerCert.Export(X509ContentType.Cert);
            ByteString issuerCertificate = issuerCertBytes.ToByteString();
            if (trustedThumbprints.Add(_app.IssuerCert.Thumbprint))
            {
                trusted.Add(issuerCertificate);
            }

            issuers.Add(issuerCertificate);

            TrustListDataType trustList = new TrustListDataType()
            {
                SpecifiedLists = (uint)(TrustListMasks.All),
                TrustedCertificates = trusted.ToArrayOf(),
                TrustedCrls = trustedCrls.ToArrayOf(),
                IssuerCertificates = issuers.ToArrayOf(),
                IssuerCrls = issuersCrls.ToArrayOf()
            };

            return trustList;
        }

        public async Task WoTConUploadAsync(string endpoint, string username, string password, byte[] bytes, string assetName)
        {
            ISession session = null;
            NodeId fileId = NodeId.Null;
            Variant fileHandle = Variant.Null;
            try
            {
                session = await ConnectSessionAsync(endpoint, username, password).ConfigureAwait(false);
                if (session == null)
                {
                    // couldn't create the session
                    throw new Exception($"Could not create session for endpoint {endpoint}!");
                }

                NodeId createNodeId = new(WoTAssetConnectionManagement_CreateAsset, (ushort)session.NamespaceUris.GetIndex("http://opcfoundation.org/UA/WoT-Con/"));
                NodeId deleteNodeId = new(WoTAssetConnectionManagement_DeleteAsset, (ushort)session.NamespaceUris.GetIndex("http://opcfoundation.org/UA/WoT-Con/"));
                NodeId parentNodeId = new(WoTAssetConnectionManagement, (ushort)session.NamespaceUris.GetIndex("http://opcfoundation.org/UA/WoT-Con/"));

                Variant assetId = new(string.Empty);

                try
                {
                    assetId = await ExecuteCommandAsync(session, createNodeId, parentNodeId, Variant.From(assetName)).ConfigureAwait(false);
                }
                catch (ServiceResultException ex)
                {
                    if (ex.StatusCode == StatusCodes.BadBrowseNameDuplicated)
                    {
                        // delete existing asset first
                        assetId = await ExecuteCommandAsync(session, deleteNodeId, parentNodeId, Variant.From(NodeId.Parse(ex.Result.LocalizedText.Text))).ConfigureAwait(false);

                        // now try again
                        assetId = await ExecuteCommandAsync(session, createNodeId, parentNodeId, Variant.From(assetName)).ConfigureAwait(false);
                    }
                    else
                    {
                        throw;
                    }
                }

                BrowseDescription nodeToBrowse = new()
                {
                    NodeId = assetId.TryGetValue(out NodeId assetNodeId)
                        ? assetNodeId
                        : throw new ServiceResultException(StatusCodes.BadUnexpectedError, $"Creating asset '{assetName}' did not return a NodeId."),
                    BrowseDirection = BrowseDirection.Forward,
                    NodeClassMask = (uint)NodeClass.Object,
                    ResultMask = (uint)BrowseResultMask.All
                };

                ReferenceDescriptionCollection references = await BrowseAsync(endpoint, username, password, nodeToBrowse, true).ConfigureAwait(false);

                if (references.Count == 0)
                {
                    throw new Exception($"Asset '{assetName}' has no FileType child node; cannot upload WoT Thing Description.");
                }

                fileId = (NodeId)references[0].NodeId;
                fileHandle = await ExecuteCommandAsync(session, MethodIds.FileType_Open, fileId, Variant.From((byte)6)).ConfigureAwait(false);

                for (int i = 0; i < bytes.Length; i += 3000)
                {
                    byte[] chunk = bytes.AsSpan(i, Math.Min(3000, bytes.Length - i)).ToArray();

                    await ExecuteCommandAsync(session, MethodIds.FileType_Write, fileId, fileHandle, Variant.From(chunk.ToByteString())).ConfigureAwait(false);
                }

                await ExecuteCommandAsync(session, MethodIds.FileType_Close, fileId, fileHandle).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to upload WoT Thing Description");

                if ((session != null) && !fileId.IsNull && !fileHandle.IsNull)
                {
                    await ExecuteCommandAsync(session, MethodIds.FileType_Close, fileId, fileHandle).ConfigureAwait(false);
                }

                throw;
            }
            finally
            {
                // session is cached in _sessions; close any leftover file handle but do NOT dispose the shared session here
                // (DisconnectAsync removes it from the cache only when no subscriptions are active)
            }
        }

        public async Task UANodesetUploadAsync(string endpoint, string username, string password, byte[] bytes)
        {
            ISession session = null;
            NodeId methodNodeId = NodeId.Null;
            Variant fileHandle = Variant.Null;
            try
            {
                session = await ConnectSessionAsync(endpoint, username, password).ConfigureAwait(false);
                if (session == null)
                {
                    // couldn't create the session
                    throw new Exception($"Could not create session for endpoint {endpoint}!");
                }

                methodNodeId = new("NodesetFileUpload", (ushort)session.NamespaceUris.GetIndex("http://opcfoundation.org/UA/WoT-Con/"));

                fileHandle = await ExecuteCommandAsync(session, MethodIds.FileType_Open, methodNodeId, Variant.From((byte)6)).ConfigureAwait(false);

                for (int i = 0; i < bytes.Length; i += 3000)
                {
                    byte[] chunk = bytes.AsSpan(i, Math.Min(3000, bytes.Length - i)).ToArray();

                    await ExecuteCommandAsync(session, MethodIds.FileType_Write, methodNodeId, fileHandle, Variant.From(chunk.ToByteString())).ConfigureAwait(false);
                }

                await ExecuteCommandAsync(session, MethodIds.FileType_Close, methodNodeId, fileHandle).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to upload WoT Thing Description");

                if ((session != null) && !methodNodeId.IsNull && !fileHandle.IsNull)
                {
                    await ExecuteCommandAsync(session, MethodIds.FileType_Close, methodNodeId, fileHandle).ConfigureAwait(false);
                }

                throw;
            }
            finally
            {
                // session is cached in _sessions; do NOT dispose the shared session here
            }
        }

        private async Task<Variant> ExecuteCommandAsync(ISession session, NodeId nodeId, NodeId parentNodeId, params Variant[] inputArguments)
        {
            try
            {
                ArrayOf<Variant> results = await session.CallAsync(parentNodeId, nodeId, CancellationToken.None, inputArguments).ConfigureAwait(false);

                if (results.Count > 0)
                {
                    return results[0];
                }

                return new Variant(string.Empty);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Executing OPC UA command failed!");
                throw;
            }
        }

        private async Task<SimpleAttributeOperandCollection> ConstructSelectClausesAsync(ISession session)
        {
            // browse the type model in the server address space to find the fields available for the event type.
            List<SimpleAttributeOperand> selectClauses = new();

            // must always request the NodeId for the condition instances.
            // this can be done by specifying an operand with an empty browse path.
            SimpleAttributeOperand operand = new SimpleAttributeOperand();

            operand.TypeDefinitionId = ObjectTypeIds.BaseEventType;
            operand.AttributeId = Attributes.NodeId;
            operand.BrowsePath = new QualifiedNameCollection();

            selectClauses.Add(operand);

            // add the fields for the selected EventTypes.
            await CollectFieldsAsync(session, ObjectTypeIds.BaseEventType, selectClauses).ConfigureAwait(false);

            return selectClauses.ToArrayOf();
        }

        private ContentFilter ConstructWhereClause(IList<NodeId> eventTypes, EventSeverity severity)
        {
            ContentFilter whereClause = new ContentFilter();

            // the code below constructs a filter that looks like this:
            // (Severity >= X OR LastSeverity >= X) AND (SuppressedOrShelved == False) AND (OfType(A) OR OfType(B))

            // add the severity.
            ContentFilterElement element1 = null;
            if (severity > EventSeverity.Min)
            {
                // select the Severity property of the event.
                SimpleAttributeOperand operand1 = new SimpleAttributeOperand();
                operand1.TypeDefinitionId = ObjectTypeIds.BaseEventType;
                operand1.BrowsePath = [new QualifiedName(BrowseNames.Severity)];
                operand1.AttributeId = Attributes.Value;

                // specify the value to compare the Severity property with.
                LiteralOperand operand2 = new LiteralOperand();
                operand2.Value = new Variant((ushort)severity);

                // specify that the Severity property must be GreaterThanOrEqual the value specified.
                element1 = whereClause.Push(FilterOperator.GreaterThanOrEqual, Variant.FromStructure(operand1), Variant.FromStructure(operand2));
            }

            // add the event types.
            ContentFilterElement element2 = null;
            if (eventTypes != null && eventTypes.Count > 0)
            {
                // save the last element.
                for (int i = 0; i < eventTypes.Count; i++)
                {
                    // we uses the 'OfType' operator to limit events to those with specified event type.
                    LiteralOperand operand1 = new LiteralOperand();
                    operand1.Value = new Variant(eventTypes[i]);
                    ContentFilterElement element3 = whereClause.Push(FilterOperator.OfType, Variant.FromStructure(operand1));

                    // need to chain multiple types together with an OR clause.
                    if (element2 != null)
                    {
                        element2 = whereClause.Push(FilterOperator.Or, Variant.FromStructure(element2), Variant.FromStructure(element3));
                    }
                    else
                    {
                        element2 = element3;
                    }
                }

                // need to link the set of event types with the previous filters.
                if (element1 != null)
                {
                    whereClause.Push(FilterOperator.And, Variant.FromStructure(element1), Variant.FromStructure(element2));
                }
            }

            return whereClause;
        }

        private async Task CollectFieldsAsync(ISession session, NodeId eventTypeId, List<SimpleAttributeOperand> eventFields)
        {
            // get the supertypes.
            ReferenceDescriptionCollection supertypes = await BrowseSuperTypesAsync(session, eventTypeId, false).ConfigureAwait(false);

            if (supertypes.Count == 0)
            {
                return;
            }

            // process the types starting from the top of the tree.
            Dictionary<NodeId, QualifiedNameCollection> foundNodes = new Dictionary<NodeId, QualifiedNameCollection>();
            QualifiedNameCollection parentPath = default;

            for (int i = supertypes.Count - 1; i >= 0; i--)
            {
                await CollectFieldsAsync(session, (NodeId)supertypes[i].NodeId, parentPath, eventFields, foundNodes).ConfigureAwait(false);
            }

            // collect the fields for the selected type.
            await CollectFieldsAsync(session, eventTypeId, parentPath, eventFields, foundNodes).ConfigureAwait(false);
        }

        private async Task CollectFieldsAsync(
            ISession session,
            NodeId nodeId,
            QualifiedNameCollection parentPath,
            List<SimpleAttributeOperand> eventFields,
            Dictionary<NodeId, QualifiedNameCollection> foundNodes)
        {
            // find all of the children of the field.
            BrowseDescription nodeToBrowse = new BrowseDescription();

            nodeToBrowse.NodeId = nodeId;
            nodeToBrowse.BrowseDirection = BrowseDirection.Forward;
            nodeToBrowse.ReferenceTypeId = ReferenceTypeIds.Aggregates;
            nodeToBrowse.IncludeSubtypes = true;
            nodeToBrowse.NodeClassMask = (uint)(NodeClass.Object | NodeClass.Variable);
            nodeToBrowse.ResultMask = (uint)BrowseResultMask.All;

            ReferenceDescriptionCollection children = await BrowseAsync(session, nodeToBrowse, false).ConfigureAwait(false);

            if (children.Count == 0)
            {
                return;
            }

            // process the children.
            for (int i = 0; i < children.Count; i++)
            {
                ReferenceDescription child = children[i];

                if (child.NodeId.IsAbsolute)
                {
                    continue;
                }

                // construct browse path.
                QualifiedNameCollection browsePath = parentPath.ToList().Append(child.BrowseName).ToArray().ToArrayOf();

                // check if the browse path is already in the list.
                if (!ContainsPath(eventFields, browsePath))
                {
                    SimpleAttributeOperand field = new SimpleAttributeOperand();

                    field.TypeDefinitionId = ObjectTypeIds.BaseEventType;
                    field.BrowsePath = browsePath;
                    field.AttributeId = (child.NodeClass == NodeClass.Variable) ? Attributes.Value : Attributes.NodeId;

                    eventFields.Add(field);
                }

                // recursively find all of the children.
                NodeId targetId = (NodeId)child.NodeId;

                // need to guard against loops.
                if (!foundNodes.ContainsKey(targetId))
                {
                    foundNodes.Add(targetId, browsePath);
                    await CollectFieldsAsync(session, (NodeId)child.NodeId, browsePath, eventFields, foundNodes).ConfigureAwait(false);
                }
            }
        }

        private bool ContainsPath(IReadOnlyList<SimpleAttributeOperand> selectClause, QualifiedNameCollection browsePath)
        {
            for (int i = 0; i < selectClause.Count; i++)
            {
                SimpleAttributeOperand field = selectClause[i];

                if (field.BrowsePath.Count != browsePath.Count)
                {
                    continue;
                }

                bool match = true;

                for (int j = 0; j < field.BrowsePath.Count; j++)
                {
                    if (field.BrowsePath[j] != browsePath[j])
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                {
                    return true;
                }
            }

            return false;
        }

        public static async Task<ReferenceDescriptionCollection> BrowseSuperTypesAsync(ISession session, NodeId typeId, bool throwOnError)
        {
            List<ReferenceDescription> supertypes = new();

            try
            {
                // find all of the children of the field.
                BrowseDescription nodeToBrowse = new BrowseDescription();

                nodeToBrowse.NodeId = typeId;
                nodeToBrowse.BrowseDirection = BrowseDirection.Inverse;
                nodeToBrowse.ReferenceTypeId = ReferenceTypeIds.HasSubtype;
                nodeToBrowse.IncludeSubtypes = false; // more efficient to use IncludeSubtypes=False when possible.
                nodeToBrowse.NodeClassMask = 0; // the HasSubtype reference already restricts the targets to Types.
                nodeToBrowse.ResultMask = (uint)BrowseResultMask.All;

                ReferenceDescriptionCollection references = await BrowseAsync(session, nodeToBrowse, throwOnError).ConfigureAwait(false);

                while (references.Count > 0)
                {
                    // should never be more than one supertype.
                    supertypes.Add(references[0]);

                    // only follow references within this server.
                    if (references[0].NodeId.IsAbsolute)
                    {
                        break;
                    }

                    // get the references for the next level up.
                    nodeToBrowse.NodeId = (NodeId)references[0].NodeId;
                    references = await BrowseAsync(session, nodeToBrowse, throwOnError).ConfigureAwait(false);
                }

                // return complete list.
                return supertypes.ToArrayOf();
            }
            catch (Exception exception)
            {
                if (throwOnError)
                {
                    throw new ServiceResultException(exception, StatusCodes.BadUnexpectedError);
                }

                return default;
            }
        }
    }
}
