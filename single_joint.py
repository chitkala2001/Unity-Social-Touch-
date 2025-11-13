# wrist_only_sender_print_smooth_deadband.py
import socket
import json
import time
import cv2
import mediapipe as mp

# ===== Config =====
UDP_IP = "127.0.0.1"   # change to your Unity machine IP if needed
UDP_PORT = 5005
MAX_HANDS = 2
SHOW_PREVIEW = True
PRINT_COORDS = True
SMOOTHING_ALPHA = 0.15   # lower => smoother (more lag). was 0.4
DEADBAND_PX = 2          # ignore jitter smaller than this many pixels
SWAP_HANDEDNESS = True   # fix selfie/mirrored camera labeling
# ==================

JOINT_INDEX = 0          # wrist
JOINT_NAME = "wrist"

# key = handedness ('left'/'right') -> last smoothed & published (x_px, y_px)
last_xy = {}

def ema(prev, cur, a):
    if prev is None:
        return cur
    return (
        int(a * cur[0] + (1 - a) * prev[0]),
        int(a * cur[1] + (1 - a) * prev[1]),
    )

sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
mp_hands = mp.solutions.hands
cap = cv2.VideoCapture(0)

with mp_hands.Hands(
    model_complexity=0,
    max_num_hands=MAX_HANDS,
    min_detection_confidence=0.5,
    min_tracking_confidence=0.5,
) as hands:
    while True:
        ok, frame = cap.read()
        if not ok:
            print("Failed to read from camera")
            break

        h, w = frame.shape[:2]
        rgb = cv2.cvtColor(frame, cv2.COLOR_BGR2RGB)
        rgb.flags.writeable = False
        result = hands.process(rgb)

        hands_out = []
        if result.multi_hand_landmarks:
            # pair landmarks with handedness labels
            labeled = []
            if result.multi_handedness:
                for i, handed in enumerate(result.multi_handedness):
                    label = handed.classification[0].label.lower()  # subject's 'left'/'right'
                    if SWAP_HANDEDNESS:
                        label = "right" if label == "left" else "left" if label == "right" else label
                    labeled.append((result.multi_hand_landmarks[i], label))
            else:
                for lm in result.multi_hand_landmarks:
                    labeled.append((lm, "unknown"))

            for lm_list, label in labeled:
                lm = lm_list.landmark[JOINT_INDEX]
                raw_x = int(lm.x * w)
                raw_y = int(lm.y * h)

                prev = last_xy.get(label)
                # exponential smoothing
                x_s, y_s = ema(prev, (raw_x, raw_y), SMOOTHING_ALPHA)

                # deadband (ignore tiny jitter)
                if prev is not None:
                    if abs(x_s - prev[0]) < DEADBAND_PX:
                        x_s = prev[0]
                    if abs(y_s - prev[1]) < DEADBAND_PX:
                        y_s = prev[1]

                # store after deadband
                last_xy[label] = (x_s, y_s)

                if PRINT_COORDS:
                    print(
                        f"{label:5s} {JOINT_NAME:5s} -> "
                        f"px=({x_s:4d},{y_s:4d}), "
                        f"norm=({lm.x:.3f},{lm.y:.3f},{lm.z:.3f})"
                    )

                joints = [{
                    "name": JOINT_NAME,
                    "index": JOINT_INDEX,
                    "x_px": x_s,
                    "y_px": y_s,
                    "x_norm": float(lm.x),
                    "y_norm": float(lm.y),
                    "z_norm": float(lm.z),  # negative is closer to camera
                }]

                hands_out.append({
                    "handedness": label,
                    "joints": joints,
                })

                if SHOW_PREVIEW:
                    text = (
                        f"{label} {JOINT_NAME} "
                        f"px=({x_s},{y_s}) "
                        f"norm=({lm.x:.2f},{lm.y:.2f},{lm.z:.2f})"
                    )
                    cv2.circle(frame, (x_s, y_s), 6, (0, 255, 0), -1)
                    cv2.putText(
                        frame, text, (x_s + 10, y_s + 10),
                        cv2.FONT_HERSHEY_SIMPLEX, 0.55, (255, 255, 255), 2
                    )

        payload = {
            "type": "hands",
            "timestamp": time.time(),
            "image_w": w,
            "image_h": h,
            "hands": hands_out,
        }

        # send to Unity (or any UDP listener)
        sock.sendto(json.dumps(payload).encode("utf-8"), (UDP_IP, UDP_PORT))

        if SHOW_PREVIEW:
            cv2.imshow("Wrist Only Sender (smoothed + deadband)", frame)
            if cv2.waitKey(1) & 0xFF == 27:  # ESC to quit
                break

cap.release()
cv2.destroyAllWindows()
