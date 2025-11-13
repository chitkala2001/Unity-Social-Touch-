using UnityEngine;
using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Collections.Generic;
using Unity.Netcode;

public class HandJointsReceiver : NetworkBehaviour
{
    [Header("UDP Settings")]
    public int port = 5005;

    [Header("Options")]
    public bool yUpForUnity = true;
    public bool autoSpawn = true;
    public GameObject jointPrefab;
    public Color leftHandColor = new(0.12f, 0.72f, 1.0f);
    public Color rightHandColor = new(1.0f, 0.35f, 0.65f);
    public float jointScale = 1.0f;

    [Serializable] public class JointMsg { public string name; public int index; public float x_m, y_m, z_m; }
    [Serializable] public class HandMsg { public string handedness; public JointMsg[] joints; }
    [Serializable] public class RootMsg { public string type; public double timestamp; public HandMsg[] hands; }

    private UdpClient udp;
    private Thread thread;
    private volatile bool running;
    private readonly Dictionary<string, Vector3> latest = new();
    
    // Changed: Use NetworkObject instead of Transform for tracking
    private readonly Dictionary<string, NetworkObject> networkObjectMap = new();
    
    private readonly object lockObj = new();
    private MaterialPropertyBlock mpbLeft, mpbRight;
    private readonly Queue<Action> mainQueue = new();

    public override void OnNetworkSpawn()
    {
        if (!IsOwner)
        {
            Debug.Log($"[Receiver] Not owner for client {NetworkManager.Singleton.LocalClientId}, skipping UDP init");
            return;
        }

        Debug.Log($"[Receiver] OnNetworkSpawn → starting UDP for client {NetworkManager.Singleton.LocalClientId}");
        StartUdp();
    }

    private void StartUdp()
    {
        mpbLeft = new MaterialPropertyBlock();
        mpbRight = new MaterialPropertyBlock();
        mpbLeft.SetColor("_Color", leftHandColor);
        mpbRight.SetColor("_Color", rightHandColor);

        udp = new UdpClient(port);
        running = true;
        thread = new Thread(ReceiveLoop) { IsBackground = true };
        thread.Start();

        Debug.Log($"[HandJointsReceiver] Listening on UDP port {port}");
    }

    void ReceiveLoop()
    {
        IPEndPoint ep = new(IPAddress.Any, 0);
        while (running)
        {
            try
            {
                byte[] data = udp.Receive(ref ep);
                string json = Encoding.UTF8.GetString(data);
                RootMsg msg = JsonUtility.FromJson<RootMsg>(json);
                if (msg == null || msg.hands == null) continue;

                foreach (var h in msg.hands)
                {
                    string hand = (h.handedness ?? "unknown").ToLowerInvariant();
                    if (h.joints == null) continue;

                    foreach (var j in h.joints)
                    {
                        Vector3 pos = new(j.x_m, yUpForUnity ? -j.y_m : j.y_m, 0);
                        string key = $"{hand}:{j.name}";
                        lock (lockObj) latest[key] = pos;

                        if (autoSpawn && !networkObjectMap.ContainsKey(key))
                            EnqueueMainThread(() => RequestSpawnJoint(hand, j.name, j.index));
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[HandJointsReceiver] " + e.Message);
            }
        }
    }

    void Update()
    {
        // Execute queued spawns first
        lock (mainQueue)
        {
            while (mainQueue.Count > 0)
                mainQueue.Dequeue()?.Invoke();
        }

        // Update positions for owned joints
        lock (lockObj)
        {
            foreach (var kv in latest)
            {
                if (networkObjectMap.TryGetValue(kv.Key, out var netObj) && netObj != null && netObj.IsOwner)
                {
                    // Direct position update - no lerp to avoid fighting with network sync
                    // Position is relative to THIS player's receiver object
                    netObj.transform.localPosition = kv.Value;
                }
            }
        }
    }

    void OnApplicationQuit()
    {
        running = false;
        try { udp?.Close(); } catch { }
        try { thread?.Abort(); } catch { }
    }

    // Request spawn from client (if not server)
    private void RequestSpawnJoint(string hand, string jointName, int index)
    {
        if (jointPrefab == null)
        {
            Debug.LogWarning("[Receiver] jointPrefab not assigned!");
            return;
        }

        string key = $"{hand}:{jointName}";
        if (networkObjectMap.ContainsKey(key))
        {
            Debug.LogWarning($"[Receiver] Joint {key} already exists, skipping spawn");
            return;
        }

        if (IsServer)
        {
            // Server spawns directly
            SpawnJointLocal(hand, jointName, index, NetworkManager.Singleton.LocalClientId);
        }
        else
        {
            // Client requests server to spawn
            Debug.Log($"[Client] Requesting spawn for {key}");
            RequestSpawnJointServerRpc(hand, jointName, index);
        }
    }

    [ServerRpc(RequireOwnership = false)]
    private void RequestSpawnJointServerRpc(string hand, string jointName, int index, ServerRpcParams rpcParams = default)
    {
        ulong requestingClientId = rpcParams.Receive.SenderClientId;
        Debug.Log($"[ServerRpc] Spawn request from {requestingClientId} for {hand}_{jointName}");

        SpawnJointLocal(hand, jointName, index, requestingClientId);
    }

    // Actual spawn logic (runs on server only)
    private void SpawnJointLocal(string hand, string jointName, int index, ulong ownerClientId)
    {
        string key = $"{hand}:{jointName}";
        
        // CRITICAL FIX: Spawn as child of THIS player's receiver object IMMEDIATELY
        // This avoids the parenting-after-spawn issue
        var go = Instantiate(jointPrefab, transform);
        go.name = $"Client{ownerClientId}_{hand}_{jointName}";
        
        // Set initial local position to zero (will be updated by UDP data)
        go.transform.localPosition = Vector3.zero;
        
        if (Mathf.Abs(jointScale - 1f) > 1e-4f)
            go.transform.localScale *= jointScale;

        // Apply color
        var r = go.GetComponentInChildren<Renderer>();
        if (r != null)
        {
            var mpb = (hand == "left") ? mpbLeft : mpbRight;
            r.SetPropertyBlock(mpb);
        }

        var netObj = go.GetComponent<NetworkObject>();
        if (netObj == null)
        {
            Debug.LogError($"[Server] jointPrefab missing NetworkObject component!");
            Destroy(go);
            return;
        }

        // Spawn with ownership AFTER it's already parented
        // This is safe because the parent (this receiver) is already spawned
        netObj.SpawnWithOwnership(ownerClientId);
        Debug.Log($"[Server] Spawned {go.name} with owner {ownerClientId}, NetworkObjectId={netObj.NetworkObjectId}");

        // Add to server's map
        networkObjectMap[key] = netObj;

        // Notify the owning client to add to their map
        NotifyJointSpawnedClientRpc(key, netObj, new ClientRpcParams
        {
            Send = new ClientRpcSendParams
            {
                TargetClientIds = new[] { ownerClientId }
            }
        });
    }

    [ClientRpc]
    private void NotifyJointSpawnedClientRpc(string key, NetworkObjectReference netObjRef, ClientRpcParams rpcParams = default)
    {
        if (netObjRef.TryGet(out NetworkObject netObj))
        {
            networkObjectMap[key] = netObj;
            Debug.Log($"[Client] Added {key} to map, NetworkObjectId={netObj.NetworkObjectId}");
            
            // REMOVED: No SetParent call here - object is already parented by server
            // The spawn replication handles the hierarchy automatically
        }
        else
        {
            Debug.LogError($"[Client] Failed to resolve NetworkObjectReference for {key}");
        }
    }

    private void EnqueueMainThread(Action a)
    {
        lock (mainQueue) mainQueue.Enqueue(a);
    }
}

