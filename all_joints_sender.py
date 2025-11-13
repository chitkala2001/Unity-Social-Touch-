import socket, json, time, cv2
import mediapipe as mp
import numpy as np
import pyrealsense2 as rs

# ================= CONFIG =================
UDP_IP   = "127.0.0.1"
UDP_PORT = 5005
MAX_HANDS = 2
SHOW_PREVIEW = True
SMOOTH_ALPHA = 0.3  # Smoothing for coordinates
FIXED_DEPTH = 0.5   # Assumed depth in meters (adjust based on your setup)
# ==========================================

CUSTOM_KEEP_INDICES = [14,13,12,11,9,5,1,6,2,7,3,10,8,4]
KEEP_NAMES = [
    "wrist",
    "thumb_cmc","thumb_mcp","thumb_tip",
    "index_mcp","index_pip","index_tip",
    "middle_pip","middle_tip",
    "ring_pip","ring_tip",
    "pinky_mcp","pinky_pip","pinky_tip"
]

SOURCE_KEEP_INDICES = [0, 1, 2, 4, 5, 6, 8, 10, 12, 14, 16, 17, 18, 20]
SRC_IDX = dict(zip(KEEP_NAMES, SOURCE_KEEP_INDICES))
OUT_IDX = dict(zip(KEEP_NAMES, CUSTOM_KEEP_INDICES))

# -------- RealSense setup (COLOR ONLY) --------
pipeline = rs.pipeline()
config = rs.config()
config.enable_stream(rs.stream.color, 640, 480, rs.format.bgr8, 30)
profile = pipeline.start(config)

# Get camera intrinsics (needed for proper coordinate conversion)
color_stream = profile.get_stream(rs.stream.color).as_video_stream_profile()
intr = color_stream.get_intrinsics()

sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
mp_hands = mp.solutions.hands.Hands(
    model_complexity=0, 
    max_num_hands=MAX_HANDS,
    min_detection_confidence=0.7,
    min_tracking_confidence=0.7
)

prev_positions = {}
frame_count = 0

print("[INFO] Starting RealSense 2D tracking (fixed depth)...")
print(f"[INFO] Using fixed depth: {FIXED_DEPTH}m")

try:
    while True:
        frames = pipeline.wait_for_frames()
        color = frames.get_color_frame()
        if not color:
            continue

        frame = np.asanyarray(color.get_data())
        h, w = frame.shape[:2]
        rgb = cv2.cvtColor(frame, cv2.COLOR_BGR2RGB)
        result = mp_hands.process(rgb)

        hands_out = []
        if result.multi_hand_landmarks:
            for hand_idx, lm_list in enumerate(result.multi_hand_landmarks):
                hand_label = (result.multi_handedness[hand_idx].classification[0].label.lower()
                              if result.multi_handedness else "unknown")
                joints = []

                for name in KEEP_NAMES:
                    src_idx = SRC_IDX[name]
                    out_idx = int(OUT_IDX[name])
                    lm = lm_list.landmark[src_idx]
                    
                    # Convert to pixel coordinates
                    px = int(lm.x * w)
                    py = int(lm.y * h)

                    # Use camera intrinsics with FIXED depth to get proper proportions
                    # This is the same formula as your original code, just with constant Z
                    X = (px - intr.ppx) / intr.fx * FIXED_DEPTH
                    Y = (py - intr.ppy) / intr.fy * FIXED_DEPTH
                    Z = 0.0  # Unity ignores this anyway

                    # Smooth
                    key = (hand_label, name)
                    if key in prev_positions:
                        prev = prev_positions[key]
                        X = prev["x_m"] * SMOOTH_ALPHA + X * (1 - SMOOTH_ALPHA)
                        Y = prev["y_m"] * SMOOTH_ALPHA + Y * (1 - SMOOTH_ALPHA)

                    joint_data = {
                        "name": name,
                        "index": out_idx,
                        "x_m": round(X, 4),
                        "y_m": round(Y, 4),
                        "z_m": 0.0
                    }
                    joints.append(joint_data)
                    prev_positions[key] = joint_data.copy()

                    if SHOW_PREVIEW:
                        cv2.circle(frame, (px, py), 3, (0, 255, 0), -1)

                hands_out.append({"handedness": hand_label, "joints": joints})

        if hands_out:
            payload = {
                "type": "hands",
                "timestamp": time.time(),
                "frame": frame_count,
                "hands": hands_out
            }
            sock.sendto(json.dumps(payload).encode("utf-8"), (UDP_IP, UDP_PORT))
            frame_count += 1

        if SHOW_PREVIEW:
            cv2.putText(frame, f"RealSense 2D | Hands: {len(hands_out)}", 
                       (10, 30), cv2.FONT_HERSHEY_SIMPLEX, 0.7, (0, 255, 0), 2)
            cv2.imshow("RealSense 2D", frame)
            if cv2.waitKey(1) & 0xFF == 27:
                break

finally:
    pipeline.stop()
    cv2.destroyAllWindows()
    print("Stopped RealSense.")