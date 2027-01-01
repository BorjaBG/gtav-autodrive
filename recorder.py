"""Synchronized 20 FPS screen and telemetry recorder for gtav-autodrive.

Pairs DirectX screen captures (dxcam) with the latest GTA V UDP telemetry
packet (port 5005) and encodes them asynchronously into a short-GOP H.264 .mp4
video alongside a flattened .parquet telemetry table.
"""

import queue
import threading
import time
import av
import cv2
import dxcam
import numpy as np
import pyarrow as pa
import pyarrow.parquet as pq

from datetime import datetime
from pathlib import Path
from typing import Any, Dict, List

from udp_bridge import TelemetryReceiver

NUM_RADAR_SECTORS = 12
RADAR_MAX_RANGE = 100.0
TARGET_WIDTH = 640
TARGET_HEIGHT = 360
TARGET_FPS = 20
SCALAR_FIELDS = (
    "tick_id",
    "timestamp_ms",
    "is_recording",
    "is_recovery",
    "steer",
    "throttle",
    "brake",
    "handbrake",
    "vel_forward",
    "vel_right",
    "yaw_rate",
    "target_speed",
    "gear",
    "gps_cmd",
    "pos_x",
    "pos_y",
    "pos_z",
    "heading",
    "has_collided",
    "is_on_road",
    "health",
)

def flatten_telemetry(frame_id: int, packet: Dict[str, Any]) -> Dict[str, Any]:
    """Flattens a raw UDP telemetry packet into a single Parquet-ready row dict.

    Copies all scalar fields and expands the 12-sector radar array into flat
    columns (r0_dist, r0_rel_speed, r0_rel_hdg, r0_type, ..., r11_type).

    Args:
        frame_id: Sequential video frame index matching the encoded .mp4 frame.
        packet: Raw telemetry dictionary received from AutoDriveMod over UDP.

    Returns:
        A flat dictionary ready to be appended to the Parquet table.
    """
    row: Dict[str, Any] = {"frame_id": frame_id}

    for field in SCALAR_FIELDS:
        row[field] = packet.get(field)

    radar = packet.get("radar") or []
    for i in range(NUM_RADAR_SECTORS):
        if i < len(radar) and isinstance(radar[i], dict):
            sector = radar[i]
            row[f"r{i}_dist"] = float(sector.get("d", RADAR_MAX_RANGE))
            row[f"r{i}_rel_speed"] = float(sector.get("v", 0.0))
            row[f"r{i}_rel_hdg"] = float(sector.get("h", 0.0))
            row[f"r{i}_type"] = int(sector.get("t", 0))
        else:
            row[f"r{i}_dist"] = RADAR_MAX_RANGE
            row[f"r{i}_rel_speed"] = 0.0
            row[f"r{i}_rel_hdg"] = 0.0
            row[f"r{i}_type"] = 0

    return row

class SessionWriter:
    """Asynchronously resizes/encodes video frames and saves telemetry to Parquet.

    Uses a bounded RAM queue and a dedicated worker thread so video compression
    never blocks the 20 FPS master capture loop.
    """

    def __init__(
        self,
        session_dir: Path,
        width: int = TARGET_WIDTH,
        height: int = TARGET_HEIGHT,
        fps: int = TARGET_FPS,
    ) -> None:
        """Initializes the output session directory, H.264 encoder, and writer thread.

        Args:
            session_dir: Directory where video.mp4 and telemetry.parquet are saved.
            width: Output video width in pixels (default: 640).
            height: Output video height in pixels (default: 360).
            fps: Target video frame rate and keyframe interval / GOP size (default: 20).
        """
        session_dir.mkdir(parents=True, exist_ok=True)
        self._video_path = session_dir / "video.mp4"
        self._parquet_path = session_dir / "telemetry.parquet"

        # Configure short-GOP H.264 (1 keyframe/sec) for fast random access in PyTorch.
        self._container = av.open(str(self._video_path), mode="w")
        self._stream = self._container.add_stream("libx264", rate=fps)
        self._stream.width = width
        self._stream.height = height
        self._stream.pix_fmt = "yuv420p"
        self._stream.options = {"preset": "ultrafast", "crf": "23", "g": str(fps)}

        self._width = width
        self._height = height

        self._queue: queue.Queue = queue.Queue(maxsize=256)
        self._rows: List[Dict[str, Any]] = []
        self._thread = threading.Thread(target=self._write_loop, daemon=True)
        self._thread.start()

    def enqueue(self, frame_rgb: np.ndarray, row: Dict[str, Any]) -> bool:
        """Non-blockingly queues a captured RGB frame and its telemetry row.

        Args:
            frame_rgb: Captured RGB screen image as a NumPy array.
            row: Flattened telemetry dictionary matching this frame.

        Returns:
            True if enqueued successfully, False if the RAM queue is full.
        """
        try:
            self._queue.put_nowait((frame_rgb, row))
            return True
        except queue.Full:
            return False

    def _write_loop(self) -> None:
        """Worker loop that resizes frames, encodes them to .mp4, and buffers rows."""
        while True:
            item = self._queue.get()
            if item is None:
                break

            frame_rgb, row = item
            # INTER_AREA avoids aliasing artifacts on lane markings when downscaling.
            resized = cv2.resize(frame_rgb, (self._width, self._height), interpolation=cv2.INTER_AREA)
            vf = av.VideoFrame.from_ndarray(resized, format="rgb24")
            for pkt in self._stream.encode(vf):
                self._container.mux(pkt)
            self._rows.append(row)

    def close(self) -> int:
        """Flushes pending frames, finalizes video.mp4, and writes telemetry.parquet.

        Returns:
            Total number of synchronized frames written to disk.
        """
        self._queue.put(None)
        self._thread.join()

        # Flush remaining buffered packets from the libx264 encoder before closing.
        for pkt in self._stream.encode():
            self._container.mux(pkt)
        self._container.close()

        if len(self._rows) > 0:
            table = pa.Table.from_pylist(self._rows)
            pq.write_table(table, str(self._parquet_path))

        return len(self._rows)


def record_session(output_root: Path = Path("data")) -> None:
    """Runs the 20 FPS master recording loop pairing dxcam frames with UDP telemetry.

    Only records frames while fresh telemetry (< 50 ms) reports is_recording=True
    (toggled with F7 in GTA V). Press Ctrl+C to flush and close the session cleanly.

    Args:
        output_root: Base directory where timestamped session folders are created.
    """
    session_dir = output_root / datetime.now().strftime("session_%Y%m%d_%H%M%S")
    receiver = TelemetryReceiver()
    receiver.start()
    camera = dxcam.create(output_color="RGB")
    writer = SessionWriter(session_dir)
    period = 1.0 / TARGET_FPS
    frame_id = 0
    dropped = 0
    next_tick = time.perf_counter()

    print(f"Waiting for GTA V telemetry -> {session_dir} (press F7 in-game, Ctrl+C to stop)")

    try:
        while True:
            sleep_time = next_tick - time.perf_counter()
            if sleep_time > 0:
                time.sleep(sleep_time)
            next_tick += period
            # Reset clock if the system fell behind by > 1 frame to avoid burst catch-up.
            if time.perf_counter() - next_tick > period:
                next_tick = time.perf_counter()

            packet = receiver.get_latest(max_age_ms=50.0)
            if packet is None or not packet.get("is_recording", False):
                continue

            # dxcam returns None when the screen content has not changed since the last grab.
            frame = camera.grab()
            if frame is None:
                continue

            row = flatten_telemetry(frame_id, packet)
            if writer.enqueue(frame, row):
                frame_id += 1
            else:
                dropped += 1

    except KeyboardInterrupt:
        print("\nStopping recording...")
    finally:
        written = writer.close()
        receiver.stop()
        print(f"Saved {written} frames ({dropped} dropped) -> {session_dir}")


if __name__ == "__main__":
    record_session()
