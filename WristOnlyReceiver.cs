using UnityEngine;
using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Collections.Generic;

public class WristOnlyReceiver : MonoBehaviour
{
    [Header("UDP")]
    public int port = 5005;

    [Header("Input (camera pixel space)")]
    // If set to (0,0), we’ll use image_w/image_h from the incoming JSON.
    public Vector2 inputResolution = Vector2.zero;
    public bool invertY = true; // camera y is down, Unity y is usually up

    [Header("Pixel -> World mapping")]
    // Tune these so motion in Unity feels right
    public Vector2 screenToWorldScale = new Vector2(0.01f, 0.01f);
    public Vector2 offsetWorld = Vector2.zero;

    [Header("Targets to move")]
    public Transform leftWristTarget;
    public Transform rightWristTarget;

    [Header("Smoothing")]
    [Range(0f, 1f)] public float lerp = 0.5f;

    // --- JSON data types to match your Python payload ---
    [Serializable] public class JointMsg {
        public string name;
        public int index;
        public int x_px;
        public int y_px;
        public float x_norm;
        public float y_norm;
        public float z_norm;
    }
    [Serializable] public class HandMsg {
        public string handedness;  // "left" or "right"
        public JointMsg[] joints;  // we only send "wrist" in your script
    }
    [Serializable] public class RootMsg {
        public string type;        // "hands"
        public double timestamp;
        public int image_w;
        public int image_h;
        public HandMsg[] hands;
    }
    // ----------------------------------------------------

    private UdpClient udp;
    private Thread thread;
    private volatile bool running;
    private readonly Dictionary<string, Vector3> latest = new Dictionary<string, Vector3>();

    void Start()
    {
        udp = new UdpClient(port);
        running = true;
        thread = new Thread(ReceiveLoop) { IsBackground = true };
        thread.Start();
        Debug.Log($"[WristOnlyReceiver] Listening on UDP {port}");
    }

    void ReceiveLoop()
    {
        IPEndPoint ep = new IPEndPoint(IPAddress.Any, 0);

        while (running)
        {
            try
            {
                byte[] data = udp.Receive(ref ep);
                string json = Encoding.UTF8.GetString(data);
                RootMsg r = JsonUtility.FromJson<RootMsg>(json);
                if (r == null || r.hands == null) continue;

                float inW = inputResolution.x <= 0 ? r.image_w : inputResolution.x;
                float inH = inputResolution.y <= 0 ? r.image_h : inputResolution.y;

                foreach (var h in r.hands)
                {
                    // find the wrist joint
                    JointMsg wrist = null;
                    for (int i = 0; i < h.joints.Length; i++)
                    {
                        if (h.joints[i].name == "wrist")
                        {
                            wrist = h.joints[i];
                            break;
                        }
                    }
                    if (wrist == null) continue;

                    float px = wrist.x_px;
                    float py = wrist.y_px;
                    if (invertY) py = inH - py;

                    // center and scale from pixel → world
                    float wx = (px - inW * 0.5f) * screenToWorldScale.x + offsetWorld.x;
                    float wy = (py - inH * 0.5f) * screenToWorldScale.y + offsetWorld.y;

                    string key = (h.handedness ?? "unknown").ToLowerInvariant();
                    latest[key] = new Vector3(wx, wy, 0f);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[WristOnlyReceiver] " + e.Message);
            }
        }
    }

    void Update()
    {
        // Smoothly move right wrist
        //  if (rightWristTarget != null && latest.TryGetValue("right", out var rpos))
        //      rightWristTarget.position = Vector3.Lerp(rightWristTarget.position, rpos, lerp);

        // Smoothly move left wrist
        //  if (leftWristTarget != null && latest.TryGetValue("left", out var lpos))
        //      leftWristTarget.position = Vector3.Lerp(leftWristTarget.position, lpos, lerp);
      
      // Right wrist: set position directly (no Lerp)
    if (rightWristTarget != null && latest.TryGetValue("right", out var rpos))
        rightWristTarget.position = rpos;

    // Left wrist: set position directly (no Lerp)
    if (leftWristTarget != null && latest.TryGetValue("left", out var lpos))
        leftWristTarget.position = lpos;

        Debug.Log("Right Hand Pos = " + rightWristTarget.position + " and Left Hand Pos = " + leftWristTarget.position);
    }

    void OnApplicationQuit()
    {
        running = false;
        try { udp?.Close(); } catch {}
        try { thread?.Abort(); } catch {}
    }
}
