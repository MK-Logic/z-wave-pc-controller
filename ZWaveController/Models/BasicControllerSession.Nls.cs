// SPDX-License-Identifier: BSD-3-Clause
// SPDX-FileCopyrightText: Z-Wave Alliance <https://z-wavealliance.org>
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Utils;
using ZWave.BasicApplication.Devices;
using ZWave.BasicApplication.Enums;
using ZWave.BasicApplication.Operations;
using ZWave.CommandClasses;
using ZWave.Devices;
using ZWave.Enums;

namespace ZWaveController.Models
{
    /// <summary>
    /// Security 2 Command Class, version 2 (S2v2) with Network Layer Security (NLS).
    /// </summary>
    public partial class BasicControllerSession
    {
        private const byte SETUP_CMD_SET_NLS_CAPABILITIES = 0x17;
        private const byte SETUP_CMD_GET_NLS_CAPABILITIES = 0x18;
        private const byte NLS_CAPABILITY_SUPPORT = 0x01;
        private const int NLS_ENABLE_ATTEMPTS = 2;
        private const int NLS_NODE_LIST_MAX_ROUNDS = 256;
        private const int LEARN_MODE_POLL_MS = 200;
        private const int LEARN_MODE_MAX_WAIT_MS = 120000;
        private const int FIRMWARE_RESTART_MARGIN_SECONDS = 5;

        /// <summary>
        /// Nodes that got a new firmware and are interviewed again as soon as they can be reached.
        /// </summary>
        private readonly ConcurrentDictionary<ushort, bool> _interviewAfterFirmwareUpdate = new ConcurrentDictionary<ushort, bool>();
        private volatile bool _isLearnModeActive;

        /// <summary>
        /// Applies the S2v2 settings of the security settings dialog.
        /// </summary>
        /// <returns>false if the change is refused, then nothing has been changed</returns>
        public bool ApplyNlsSettings(bool isS2V2Enabled, bool isNlsSupportReported)
        {
            var securitySettings = ApplicationModel.ConfigurationItem.SecuritySettings;
            bool isChanged = securitySettings.IsS2V2Enabled != isS2V2Enabled || securitySettings.IsNlsSupportReported != isNlsSupportReported;
            if (_device is EndDevice)
            {
                // The module accepts a change of its NLS support only while it is not included.
                if (isChanged && _device.Id != 0)
                {
                    Logger.LogFail("The S2 version and the NLS Support cannot be changed while the End Device is included. Reset it first.");
                    return false;
                }
            }
            else if (!isS2V2Enabled && _device.Network.Nls.OwnNlsState == 1 && HasOtherNodes())
            {
                // CC:009F.02.00.11.019: NLS cannot be disabled while the node is included.
                Logger.LogFail("S2 version 1 cannot be selected while NLS is enabled. Reset the controller first.");
                return false;
            }

            bool wasNlsEnabled = _device.Network.Nls.OwnNlsState == 1;
            securitySettings.IsS2V2Enabled = isS2V2Enabled;
            securitySettings.IsNlsSupportReported = isNlsSupportReported;
            InitNls();
            if (_device is Controller && !isS2V2Enabled && wasNlsEnabled)
            {
                Logger.LogWarning("The Z-Wave module keeps NLS enabled for the controller itself until the next reset.");
            }
            return true;
        }

        /// <summary>
        /// Brings the NLS state of the host in line with the security settings and with the abilities of the module.
        /// </summary>
        private void InitNls()
        {
            var securitySettings = ApplicationModel.ConfigurationItem.SecuritySettings;
            var nls = _device.Network.Nls;
            nls.OwnEnabled -= OnOwnNlsEnabled;
            nls.OwnEnabled += OnOwnNlsEnabled;
            nls.InsecureRequestRefused -= OnInsecureRequestRefused;
            nls.InsecureRequestRefused += OnInsecureRequestRefused;
            nls.TestSuppressJoiningNlsSupport = !securitySettings.IsNlsSupportReported;

            bool isSupported = IsNlsSupportedByModule();
            nls.FirmwareSupportsNls = isSupported;
            if (!securitySettings.IsS2V2Enabled)
            {
                nls.NlsCapable = false;
                Logger.Log("S2 version 1 is used, NLS is not supported.");
                return;
            }
            // The host bootstraps an End Device of the system test library itself, so S2v2 does not depend on its module.
            if (!isSupported && _device.Library != Libraries.EndDeviceSysTestLib)
            {
                nls.NlsCapable = false;
                Logger.LogWarning("The Z-Wave module does not support NLS, S2 version 1 is used instead of version 2.");
                return;
            }
            if (!nls.NlsCapable)
            {
                ActivateNls();
            }
            Logger.Log($"S2 version 2 is used, NLS is {(nls.OwnNlsState == 1 ? "enabled" : "not enabled yet")} for the own node.");
        }

        private bool IsNlsSupportedByModule()
        {
            if (_device is EndDevice)
            {
                return SetEndDeviceNlsCapabilities();
            }
            var supported = _device.SupportedSerialApiCommands;
            return supported != null &&
                supported.Contains((byte)CommandTypes.CmdZWaveEnableNodeNls) &&
                supported.Contains((byte)CommandTypes.CmdZWaveControllerNodeSendProtocolData);
        }

        /// <summary>
        /// Turns the host NLS support on. The role, the known nodes and the state stored in the module come first, so a controller
        /// that has been included by another one does not enable NLS for itself, and the module is not told what it already knows.
        /// </summary>
        private void ActivateNls()
        {
            var nls = _device.Network.Nls;
            (_device as Controller)?.SyncNlsRole();
            foreach (var nodeId in GetOtherNodeIds())
            {
                nls.Registry.Set(nodeId, 0, _device.Network.GetGrantedKeys(nodeId));
            }
            _device.SyncNlsStateFromModule();
            nls.NlsCapable = true;
        }

        private ushort[] GetOtherNodeIds()
        {
            return ApplicationModel.ConfigurationItem.Nodes
                .Where(x => x.Item.EndPointId == 0 && x.Item.Id != 0 && x.Item.Id != _device.Id)
                .Select(x => x.Item.Id)
                .Distinct()
                .ToArray();
        }

        private bool HasOtherNodes()
        {
            return GetOtherNodeIds().Length > 0;
        }

        /// <summary>
        /// Sets the NLS Support an End Device module reports in its KEX Report. The module accepts it only while it is not included
        /// and keeps it in its NVM.
        /// </summary>
        /// <returns>true if the module knows the NLS capabilities</returns>
        private bool SetEndDeviceNlsCapabilities()
        {
            var securitySettings = ApplicationModel.ConfigurationItem.SecuritySettings;
            bool isRequested = securitySettings.IsS2V2Enabled && securitySettings.IsNlsSupportReported;
            if (_device.Id == 0)
            {
                _device.SerialApiSetup(SETUP_CMD_SET_NLS_CAPABILITIES, isRequested ? NLS_CAPABILITY_SUPPORT : (byte)0);
            }
            var result = _device.SerialApiSetup(SETUP_CMD_GET_NLS_CAPABILITIES);
            if (!result || result.ByteArray == null || result.ByteArray.Length < 2)
            {
                return false;
            }
            bool isReported = (result.ByteArray[1] & NLS_CAPABILITY_SUPPORT) != 0;
            if (isReported != isRequested)
            {
                Logger.LogWarning($"The End Device {(isReported ? "reports" : "does not report")} NLS Support, which differs from the security settings.");
            }
            return true;
        }

        /// <summary>
        /// Turns the host NLS support off for a reset. Otherwise NLS would be enabled for the Node ID the controller had before the
        /// reset, because the new one is read later.
        /// </summary>
        /// <returns>whether the NLS support was on and has to be resumed</returns>
        private bool SuspendNlsForReset()
        {
            bool wasCapable = _device.Network.Nls.NlsCapable;
            _device.Network.Nls.NlsCapable = false;
            return wasCapable;
        }

        private void ResumeNlsAfterReset(bool wasCapable, bool isReset)
        {
            if (!wasCapable)
            {
                return;
            }
            if (isReset)
            {
                // The role has been read again, and a Primary Controller enables NLS for itself in its new network.
                _device.Network.Nls.NlsCapable = true;
            }
            else
            {
                ActivateNls();
            }
        }

        /// <summary>
        /// The own node got NLS enabled. If another controller did it, the other nodes with NLS are read from the SIS.
        /// </summary>
        private void OnOwnNlsEnabled()
        {
            var controller = _device as Controller;
            Logger.LogOk("NLS is enabled for the own node.");
            if (controller == null || controller.Network.Nls.IsSisOrPrimary)
            {
                return;
            }
            Task.Run(() =>
            {
                // The SIS may enable NLS while the inclusion of the own node is still being completed.
                for (int waited = 0; _isLearnModeActive && waited < LEARN_MODE_MAX_WAIT_MS; waited += LEARN_MODE_POLL_MS)
                {
                    Thread.Sleep(LEARN_MODE_POLL_MS);
                }
                if (_device == controller)
                {
                    // The node that has enabled NLS is the only other one known with NLS at this time.
                    ushort enablingNodeId = controller.Network.Nls.Registry.Snapshot()
                        .FirstOrDefault(x => x.NlsState == 1 && x.NodeId != controller.Id)?.NodeId ?? 0;
                    CheckNlsStateInModule(controller, controller.Id);
                    CheckNlsStateInModule(controller, enablingNodeId);
                    ReadNlsNodeList(controller, enablingNodeId);
                }
            });
        }

        private void OnInsecureRequestRefused(ushort nodeId, byte requestCommand)
        {
            Logger.LogWarning($"The Z-Wave module accepted a non-secure protocol command 0x{requestCommand:X2} of node {nodeId} although NLS is enabled. The reply has been suppressed.");
        }

        /// <summary>
        /// Logs whether the module has stored a node as NLS enabled. The module decides by this whether it requests the encryption of its
        /// own protocol commands, for instance of a Node Range Info.
        /// </summary>
        private void CheckNlsStateInModule(Controller controller, ushort nodeId)
        {
            if (nodeId == 0 || !controller.SupportedSerialApiCommands.Contains((byte)CommandTypes.CmdZWaveGetNodeNlsState))
            {
                return;
            }
            var result = controller.GetNodeNlsState(new NodeTag(nodeId));
            if (result && result.IsNlsEnabled)
            {
                Logger.Log($"The Z-Wave module has NLS enabled for node {nodeId}.");
            }
            else
            {
                Logger.LogWarning($"The Z-Wave module does not have NLS enabled for node {nodeId}, protocol commands to it are not encrypted.");
            }
        }

        private void ReadNlsNodeList(Controller controller, ushort enablingNodeId)
        {
            controller.GetSucNodeId();
            ushort sisId = controller.SucNodeId;
            if (sisId == 0 || sisId == controller.Id)
            {
                // Without a SIS the Primary Controller has enabled NLS and keeps the list.
                sisId = enablingNodeId;
            }
            if (sisId == 0)
            {
                Logger.LogWarning("There is no SIS or Primary Controller known to read the NLS Node List from.");
                return;
            }

            var network = controller.Network;
            var sis = new NodeTag(sisId);
            var reports = NlsNodeListCodec.Walk(
                startNodeId => RequestNlsNodeList(sis, startNodeId) ?? RequestNlsNodeList(sis, startNodeId),
                0, NLS_NODE_LIST_MAX_ROUNDS, out string stopReason);
            int count = 0;
            foreach (var entry in reports.SelectMany(x => x.Entries).Where(x => x.NlsState == 1 && x.NodeId != 0 && x.NodeId != controller.Id))
            {
                var node = new NodeTag(entry.NodeId);
                if (!network.IsSecuritySchemesSpecified(node))
                {
                    network.SetSecuritySchemes(entry.NodeId, GetSchemes(entry.GrantedKeys));
                    network.SetSecuritySchemesSpecified(node);
                }
                network.Nls.OnNodeNlsEnabled(entry.NodeId, entry.GrantedKeys);
                count++;
            }
            if (stopReason == "end")
            {
                Logger.LogOk($"NLS Node List of node {sisId} read, {count} other node(s) with NLS.");
            }
            else
            {
                Logger.LogWarning($"NLS Node List of node {sisId} is incomplete ({stopReason}), {count} other node(s) with NLS read.");
            }
        }

        private byte[] RequestNlsNodeList(NodeTag node, ushort startNodeId)
        {
            return RequestSecurely(node, NlsNodeListCodec.BuildGet(startNodeId), COMMAND_CLASS_SECURITY_2_V2.NLS_NODE_LIST_REPORT.ID);
        }

        /// <summary>
        /// Security schemes of a granted keys bitmask, as in the KEX Set Command.
        /// </summary>
        private static SecuritySchemes[] GetSchemes(byte grantedKeys)
        {
            var ret = new List<SecuritySchemes>();
            if ((grantedKeys & 0x04) != 0) ret.Add(SecuritySchemes.S2_ACCESS);
            if ((grantedKeys & 0x02) != 0) ret.Add(SecuritySchemes.S2_AUTHENTICATED);
            if ((grantedKeys & 0x01) != 0) ret.Add(SecuritySchemes.S2_UNAUTHENTICATED);
            if ((grantedKeys & 0x80) != 0) ret.Add(SecuritySchemes.S0);
            return ret.ToArray();
        }

        /// <summary>
        /// Part of the interview of a node: finds out its NLS state, and as SIS or Primary Controller enables NLS if the node supports it
        /// but has it not enabled yet (CC:009F.02.00.11.023). Any other controller only reads the state (CC:009F.02.00.11.017, CC:009F.02.00.12.005).
        /// </summary>
        private void UpdateNodeNlsState(NodeTag node)
        {
            var network = _device.Network;
            var nls = network.Nls;
            if (!(_device is Controller) || node.Id == 0 || node.Id == _device.Id || node.EndPointId != 0 || network.IsVirtual(node))
            {
                return;
            }
            if (!nls.NlsCapable)
            {
                return;
            }
            if (nls.Registry.Get(node.Id) == null)
            {
                nls.Registry.Set(node.Id, 0, network.GetGrantedKeys(node.Id));
            }
            if (network.GetNlsState(node) || !network.HasSecurityScheme(node, SecuritySchemeSet.ALLS2) || !IsS2V2Node(node))
            {
                return;
            }

            var state = RequestNlsState(node);
            if (state == null)
            {
                Logger.LogWarning($"Node {node} did not answer the NLS State Get.");
                return;
            }
            bool isEnabled = state.properties1.nlsState == 1;
            if (!isEnabled && nls.ShouldEnableJoiningNode(state.properties1.capability == 1))
            {
                for (int i = 0; i < NLS_ENABLE_ATTEMPTS && !isEnabled; i++)
                {
                    var stateSet = new COMMAND_CLASS_SECURITY_2_V2.NLS_STATE_SET() { nlsState = 1 };
                    var send = new SendDataOperation(network, node, stateSet, ControllerSessionsContainer.Config.TxOptions);
                    send.SubstituteSettings.SetFlag(SubstituteFlags.UseSecurity);
                    if (_device.Execute(send))
                    {
                        state = RequestNlsState(node);
                        isEnabled = state != null && state.properties1.nlsState == 1;
                    }
                }
                if (!isEnabled)
                {
                    Logger.LogFail($"NLS could not be enabled for node {node}.");
                    return;
                }
            }
            if (isEnabled)
            {
                // The module follows through the event of the NlsContext.
                network.SetNlsState(node, true);
                Logger.LogOk($"NLS is enabled for node {node}.");
            }
        }

        private bool IsS2V2Node(NodeTag node)
        {
            var versionGet = new COMMAND_CLASS_VERSION_V2.VERSION_COMMAND_CLASS_GET() { requestedCommandClass = COMMAND_CLASS_SECURITY_2.ID };
            var request = new RequestDataOperation(_device.Network, NodeTag.Empty, node, versionGet, ControllerSessionsContainer.Config.TxOptions,
                new[]
                {
                    new ByteIndex(COMMAND_CLASS_VERSION_V2.ID),
                    new ByteIndex(COMMAND_CLASS_VERSION_V2.VERSION_COMMAND_CLASS_REPORT.ID),
                    new ByteIndex(COMMAND_CLASS_SECURITY_2.ID)
                },
                _device.Network.RequestTimeoutMs);
            var result = (RequestDataResult)_device.Execute(request);
            return result && result.Command != null && result.Command.Length > 3 && result.Command[3] >= COMMAND_CLASS_SECURITY_2_V2.VERSION;
        }

        private COMMAND_CLASS_SECURITY_2_V2.NLS_STATE_REPORT RequestNlsState(NodeTag node)
        {
            byte[] report = RequestSecurely(node, new COMMAND_CLASS_SECURITY_2_V2.NLS_STATE_GET(), COMMAND_CLASS_SECURITY_2_V2.NLS_STATE_REPORT.ID);
            return report != null && report.Length > 2 ? (COMMAND_CLASS_SECURITY_2_V2.NLS_STATE_REPORT)report : null;
        }

        /// <summary>
        /// Sends a Security 2 Command encrypted and returns the report, or null if none was received with S2 encryption.
        /// </summary>
        private byte[] RequestSecurely(NodeTag node, byte[] command, byte reportId)
        {
            var request = new RequestDataOperation(_device.Network, NodeTag.Empty, node, command, ControllerSessionsContainer.Config.TxOptions,
                new[] { new ByteIndex(COMMAND_CLASS_SECURITY_2_V2.ID), new ByteIndex(reportId) },
                _device.Network.RequestTimeoutMs);
            request.SubstituteSettings.SetFlag(SubstituteFlags.UseSecurity);
            var result = (RequestDataResult)_device.Execute(request);
            return result && NlsProtocolPolicy.IsS2(result.RxSecurityScheme) ? result.Command : null;
        }

        /// <summary>
        /// A node got a new firmware, which may have added S2v2. It is interviewed again after its restart, or when it wakes up, and
        /// then gets NLS enabled (CC:009F.02.00.11.023).
        /// </summary>
        public void InterviewAfterFirmwareUpdate(NodeTag node, int restartTimeSeconds)
        {
            var device = _device;
            if (!(device is Controller) || !device.Network.Nls.NlsCapable || device.Network.GetNlsState(node) ||
                !device.Network.HasSecurityScheme(node, SecuritySchemeSet.ALLS2))
            {
                return;
            }
            _interviewAfterFirmwareUpdate[node.Id] = true;
            if (!device.Network.IsDeviceListening(node))
            {
                Logger.Log($"Node {node} is interviewed again when it wakes up.");
                return;
            }
            Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(restartTimeSeconds + FIRMWARE_RESTART_MARGIN_SECONDS));
                if (_device == device && _interviewAfterFirmwareUpdate.TryRemove(node.Id, out _))
                {
                    RequestNodeInfo(new NodeTag(node.Id), null);
                }
            });
        }

        private void InterviewOnWakeUp(NodeTag node)
        {
            if (!_interviewAfterFirmwareUpdate.TryRemove(node.Id, out _))
            {
                return;
            }
            // The node must not be sent back to sleep during the interview.
            SetWakeupDelayed();
            Task.Run(() =>
            {
                try
                {
                    RequestNodeInfo(new NodeTag(node.Id), null);
                }
                finally
                {
                    UnSetWakeupDelayed();
                }
            });
        }
    }
}
