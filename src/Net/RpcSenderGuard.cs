using System;
using HarmonyLib;

namespace ValheimServerGuide.Net
{
    /// Server only. A routed RPC carries its sender id inside the packet, written by the
    /// client, and vanilla does not check it. Drop any packet whose sender id is not the
    /// id of the connection it arrived on, so handlers can trust `sender`.
    [HarmonyPatch(typeof(ZRoutedRpc), "RPC_RoutedRPC")]
    internal static class RpcSenderGuard
    {
        private static DateTime _nextWarning = DateTime.MinValue;
        private static int _dropped;

        private static bool Prefix(ZRpc rpc, ZPackage pkg)
        {
            try
            {
                if (ZNet.instance == null || !ZNet.instance.IsServer()) return true;

                long sender;
                var start = pkg.GetPos();
                try
                {
                    pkg.ReadLong();          // message id
                    sender = pkg.ReadLong(); // claimed sender
                }
                finally { pkg.SetPos(start); }

                foreach (var peer in ZNet.instance.GetPeers())
                {
                    if (peer.m_rpc != rpc) continue;
                    if (peer.m_uid == sender) return true;
                    Warn(peer.m_uid);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug($"[rpc-guard] check skipped: {ex.Message}");
                return true;
            }
        }

        private static void Warn(long peerId)
        {
            _dropped++;
            if (DateTime.UtcNow < _nextWarning) return;
            _nextWarning = DateTime.UtcNow.AddSeconds(30);
            Plugin.Log.LogWarning($"[rpc-guard] dropped {_dropped} network message(s) with a wrong sender id " +
                                  $"(latest from connection {peerId}).");
            _dropped = 0;
        }
    }
}
