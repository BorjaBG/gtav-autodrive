"""UDP communication bridge between Python and the GTA V C# AutoDriveMod.

Provides:
    - TelemetryReceiver: background listener on UDP port 5005 keeping the latest
      telemetry packet with freshness and out-of-order filtering.
    - CommandSender: fire-and-forget JSON command sender to UDP port 5006.
"""

import json
import socket
import threading
import time
from typing import Any, Dict, Optional


class TelemetryReceiver:
    """Listens for GTA V telemetry packets over UDP on a background thread.

    Always retains only the newest valid packet ("latest-state" pattern) so the
    main capture/inference loop never reads stale queued data.
    """

    def __init__(self, host: str = "127.0.0.1", port: int = 5005) -> None:
        """Initializes and binds the UDP listening socket.

        Args:
            host: Local IP address to bind to.
            port: Local UDP port to listen on (default: 5005).
        """
        self._sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self._sock.bind((host, port))
        # Timeout lets the background loop check _running periodically on Windows
        # so stop() does not hang waiting for a packet.
        self._sock.settimeout(0.5)

        self._lock = threading.Lock()
        self._latest: Optional[Dict[str, Any]] = None
        self._last_rx_time: float = 0.0
        self._last_tick_id: int = -1

        self._running = False
        self._thread: Optional[threading.Thread] = None

    def start(self) -> None:
        """Starts the background UDP receiver thread."""
        self._running = True
        self._thread = threading.Thread(target=self._recv_loop, daemon=True)
        self._thread.start()

    def stop(self) -> None:
        """Stops the receiver thread and closes the UDP socket."""
        self._running = False
        if self._thread is not None:
            self._thread.join(timeout=1.0)
        self._sock.close()

    def _recv_loop(self) -> None:
        """Continuously drains the UDP socket and stores the latest valid packet."""
        while self._running:
            try:
                data, _ = self._sock.recvfrom(4096)
                packet = json.loads(data.decode("utf-8"))
            except socket.timeout:
                continue
            except OSError:
                break
            except (json.JSONDecodeError, UnicodeDecodeError):
                continue

            tick_id = packet.get("tick_id", -1)
            with self._lock:
                now = time.perf_counter()
                # Drop out-of-order packets, unless > 1 s has elapsed (e.g., mod reloaded in GTA V).
                if tick_id <= self._last_tick_id and (now - self._last_rx_time) < 1.0:
                    continue
                self._latest = packet
                self._last_tick_id = tick_id
                self._last_rx_time = now

    def get_latest(self, max_age_ms: float = 50.0) -> Optional[Dict[str, Any]]:
        """Returns the most recent telemetry packet if it is still fresh.

        Args:
            max_age_ms: Maximum allowed age in milliseconds before considering
                the telemetry stale.

        Returns:
            The latest telemetry dictionary, or None if no fresh packet is available.
        """
        with self._lock:
            if self._latest is None:
                return None
            age_ms = (time.perf_counter() - self._last_rx_time) * 1000.0
            if age_ms > max_age_ms:
                return None
            return self._latest


class CommandSender:
    """Sends discrete JSON control commands to the GTA V C# mod over UDP."""

    def __init__(self, host: str = "127.0.0.1", port: int = 5006) -> None:
        """Initializes the UDP sender socket.

        Args:
            host: Target IP address (default: 127.0.0.1).
            port: Target UDP port (default: 5006).
        """
        self._sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self._addr = (host, port)

    def send(self, cmd: Dict[str, Any]) -> bool:
        """Serializes and sends a command dictionary, omitting None values.

        Args:
            cmd: Command payload dictionary.

        Returns:
            True if the packet was sent without error, False otherwise.
        """
        try:
            clean = {k: v for k, v in cmd.items() if v is not None}
            data = json.dumps(clean).encode("utf-8")
            self._sock.sendto(data, self._addr)
            return True
        except Exception:
            return False

    def set_env(
        self,
        weather: Optional[str] = None,
        hour: Optional[int] = None,
        pause_clock: Optional[bool] = None,
        traffic: Optional[float] = None,
        peds: Optional[float] = None,
    ) -> bool:
        """Updates weather, time of day, and traffic/pedestrian density in GTA V.

        Args:
            weather: GTA V weather name (e.g., "ExtraSunny", "Clear", "Rain").
            hour: Hour of day in [0, 23].
            pause_clock: Whether to freeze the in-game clock.
            traffic: Traffic density multiplier in [0.0, 1.0], or < 0 to disable override.
            peds: Pedestrian density multiplier in [0.0, 1.0], or < 0 to disable override.

        Returns:
            True if sent successfully, False otherwise.
        """
        return self.send({
            "cmd": "set_env",
            "weather": weather,
            "hour": hour,
            "pause_clock": pause_clock,
            "traffic": traffic,
            "peds": peds,
        })

    def set_gps(self, gps_cmd: int) -> bool:
        """Sets the high-level GPS navigation command exported in telemetry.

        Args:
            gps_cmd: Discrete command code (0=straight, 1=left, 2=right, 3/4=lane change).

        Returns:
            True if sent successfully, False otherwise.
        """
        return self.send({
            "cmd": "set_gps",
            "gps_cmd": gps_cmd,
        })

    def set_target_speed(self, target_speed: float) -> bool:
        """Sets the target cruising speed exported in telemetry.

        Args:
            target_speed: Desired speed in meters per second.

        Returns:
            True if sent successfully, False otherwise.
        """
        return self.send({
            "cmd": "set_target_speed",
            "target_speed": target_speed,
        })

    def reset(
        self,
        x: float,
        y: float,
        z: float,
        heading: Optional[float] = None,
    ) -> bool:
        """Teleports, stops, and repairs the player's vehicle at the given coordinates.

        Args:
            x: World X coordinate.
            y: World Y coordinate.
            z: World Z coordinate.
            heading: Optional vehicle heading in degrees.

        Returns:
            True if sent successfully, False otherwise.
        """
        return self.send({
            "cmd": "reset",
            "x": x,
            "y": y,
            "z": z,
            "heading": heading,
        })

    def close(self) -> None:
        """Closes the underlying UDP socket."""
        self._sock.close()
