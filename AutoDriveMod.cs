using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using GTA;
using GTA.Native;
using GTA.Math;
using GTA.UI;
using GTA.Input;


namespace AutoDriveMod;

/// <summary>
/// Main ScriptHookVDotNet v3 script for gtav-autodrive.
/// Exports vehicle telemetry and 12-sector radar data over UDP (port 5005) on every tick,
/// and listens for discrete environment/reset commands from Python over UDP (port 5006).
/// </summary>
public class AutoDriveMod : Script
{
    private bool _isRecording = false;
    private bool _isRecovery = false;
    private long _tickId = 0;
    private float _targetSpeed = 20.0f; // m/s (~72 km/h default)
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly UdpClient _udpSender = new UdpClient();
    private readonly IPEndPoint _pythonEndpoint = new IPEndPoint(IPAddress.Loopback, 5005);
    private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
    private int _gpsCmd = 0;
    private const float RadarMaxRange = 100.0f; // meters
    private const int NumRadarSectors = 12;

    private readonly UdpClient _udpReceiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 5006));
    private float _trafficDensity = -1.0f; // < 0 disables the override and hands control back to GTA V
    private float _pedDensity = -1.0f;

    /// <summary>
    /// Initializes the script to run on every game frame (Interval = 0)
    /// and subscribes to ScriptHookVDotNet lifecycle events.
    /// </summary>
    public AutoDriveMod()
    {
        Interval = 0;
        Tick += OnTick;
        KeyDown += OnKeyDown;
        Aborted += OnAborted;
    }

    /// <summary>
    /// Main loop executed on every game frame (~60 Hz).
    /// Polls incoming commands, applies density overrides, and—when the player is in a vehicle—
    /// collects and sends the full telemetry packet over UDP.
    /// </summary>
    /// <param name="sender">SHVDN event source.</param>
    /// <param name="e">Event arguments.</param>
    private void OnTick(object sender, EventArgs e)
    {
        Vehicle vehicle = Game.Player.Character.CurrentVehicle;

        // Poll commands and apply density overrides before checking for a vehicle
        // so UDP packets do not queue up and traffic stays controlled while on foot.
        PollCommands(vehicle);
        ApplyDensityOverrides();
        if (vehicle == null) return;

        _tickId++;

        // Inputs
        long timestampMs = _stopwatch.ElapsedMilliseconds;
        float steer = Controls.GetControlNormal(ControlType.PlayerControl, ControlAction.VehicleMoveLeftRight);
        float throttle = Controls.GetControlNormal(ControlType.PlayerControl, ControlAction.VehicleAccelerate);
        float brake = Controls.GetControlNormal(ControlType.PlayerControl, ControlAction.VehicleBrake);
        bool handbrake = Controls.IsControlPressed(ControlType.PlayerControl, ControlAction.VehicleHandbrake);

        // Vehicle state
        Vector3 vel = vehicle.Velocity;
        float velForward = Vector3.Dot(vel, vehicle.ForwardVector);
        float velRight = Vector3.Dot(vel, vehicle.RightVector);
        float yawRate = vehicle.LocalRotationVelocity.Z;
        int gear = vehicle.CurrentGear;

        // Evaluation and security
        Vector3 pos = vehicle.Position;
        float heading = vehicle.Heading;
        bool hasCollided = vehicle.HasCollided;
        float health = vehicle.BodyHealth;
        bool isOnRoad = Function.Call<bool>(Hash.IS_POINT_ON_ROAD, pos.X, pos.Y, pos.Z, vehicle);

        var packet = new TelemetryPacket
        {
            tick_id = _tickId,
            timestamp_ms = timestampMs,
            is_recording = _isRecording,
            is_recovery = _isRecovery,
            steer = steer,
            throttle = throttle,
            brake = brake,
            handbrake = handbrake,
            vel_forward = velForward,
            vel_right = velRight,
            yaw_rate = yawRate,
            target_speed = _targetSpeed,
            gear = gear,
            gps_cmd = _gpsCmd,
            pos_x = pos.X,
            pos_y = pos.Y,
            pos_z = pos.Z,
            heading = heading,
            has_collided = hasCollided,
            is_on_road = isOnRoad,
            health = health,
            radar = ComputeRadar(vehicle)
        };

        string payload = _json.Serialize(packet);
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        try
        {
            _udpSender.Send(bytes, bytes.Length, _pythonEndpoint);
        }
        catch (SocketException)
        {
            // Ignore transient network errors so the script stays alive in-game.
        }
    }

    /// <summary>
    /// Handles discrete keyboard shortcuts (fires once per key press).
    /// </summary>
    /// <param name="sender">Event source.</param>
    /// <param name="e">Key event data.</param>
    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F7)
        {
            _isRecording = !_isRecording;
            Notification.PostTicker($"AutoDrive: {(_isRecording ? "Recording" : "Stopped")}", false);
        }
    }

    /// <summary>
    /// Closes UDP sockets when the script is unloaded or reloaded in SHVDN,
    /// preventing port 5006 from staying bound.
    /// </summary>
    /// <param name="sender">Event source.</param>
    /// <param name="e">Event arguments.</param>
    private void OnAborted(object sender, EventArgs e)
    {
        _udpSender.Close();
        _udpReceiver.Close();
    }

    /// <summary>
    /// Maps a relative angle from the vehicle's nose to one of the 12 asymmetric radar sectors.
    /// Higher angular resolution in front (12-17 deg) and wider sectors on sides/rear (40-50 deg).
    /// </summary>
    /// <param name="angleDeg">Angle in degrees in [-180, 180], where 0 is straight ahead, positive is right, and negative is left.</param>
    /// <returns>Sector index in [0, 11].</returns>
    private int GetSectorIndex(float angleDeg)
    {
        if (angleDeg >= -6f && angleDeg < 6f) return 0;
        if (angleDeg >= 6f && angleDeg < 18f) return 1;
        if (angleDeg >= 18f && angleDeg < 35f) return 2;
        if (angleDeg >= 35f && angleDeg < 65f) return 3;
        if (angleDeg >= 65f && angleDeg < 115f) return 4;
        if (angleDeg >= 115f && angleDeg < 155f) return 5;
        if (angleDeg >= -155f && angleDeg < -115f) return 7;
        if (angleDeg >= -115f && angleDeg < -65f) return 8;
        if (angleDeg >= -65f && angleDeg < -35f) return 9;
        if (angleDeg >= -35f && angleDeg < -18f) return 10;
        if (angleDeg >= -18f && angleDeg < -6f) return 11;
        return 6; // Rear center: >= 155 deg or < -155 deg
    }

    /// <summary>
    /// Projects a nearby entity into the ego vehicle's local frame and updates the corresponding
    /// radar sector if this entity is closer than the sector's current detection.
    /// </summary>
    /// <param name="sectors">Array of 12 radar sectors to update.</param>
    /// <param name="ego">Player-controlled vehicle.</param>
    /// <param name="target">Detected nearby entity (vehicle or pedestrian).</param>
    /// <param name="entityType">Entity type code (1 = vehicle, 2 = pedestrian).</param>
    private void UpdateSector(RadarSector[] sectors, Vehicle ego, Entity target, int entityType)
    {
        Vector3 delta = target.Position - ego.Position;
        float dist = delta.Length();

        if (dist < 0.01f || dist >= RadarMaxRange)
        {
            return;
        }

        // Project onto local vehicle axes (0 deg = front, + = right, - = left)
        float localFwd = Vector3.Dot(delta, ego.ForwardVector);
        float localRight = Vector3.Dot(delta, ego.RightVector);
        float angleDeg = (float)(Math.Atan2(localRight, localFwd) * (180.0 / Math.PI));

        int idx = GetSectorIndex(angleDeg);
        if (dist >= sectors[idx].d)
        {
            return;
        }

        // Relative closing speed (< 0 approaching, > 0 moving away)
        Vector3 relVel = target.Velocity - ego.Velocity;
        float relSpeed = Vector3.Dot(relVel, delta / dist);

        // Cosine of relative heading (+1 same direction, -1 oncoming, 0 perpendicular)
        float relHeadingCos = Vector3.Dot(ego.ForwardVector, target.ForwardVector);

        sectors[idx] = new RadarSector
        {
            d = dist,
            v = relSpeed,
            h = relHeadingCos,
            t = entityType
        };
    }

    /// <summary>
    /// Scans nearby vehicles and pedestrians within <see cref="RadarMaxRange"/> and builds
    /// the current 12-sector asymmetric radar state.
    /// </summary>
    /// <param name="ego">Player vehicle acting as the radar origin.</param>
    /// <returns>Array of 12 <see cref="RadarSector"/> entries with the closest entity per sector.</returns>
    private RadarSector[] ComputeRadar(Vehicle ego)
    {
        var sectors = new RadarSector[NumRadarSectors];

        // Initialize d = RadarMaxRange (instead of 0) so an empty sector represents
        // "clear up to max range" and allows min-distance filtering in UpdateSector.
        for (int i = 0; i < NumRadarSectors; i++)
        {
            sectors[i].d = RadarMaxRange;
        }

        foreach (var veh in World.GetNearbyVehicles(ego.Position, RadarMaxRange))
        {
            if (veh == null || veh == ego || !veh.Exists()) continue;

            UpdateSector(sectors, ego, veh, 1);
        }

        foreach (var ped in World.GetNearbyPeds(ego.Position, RadarMaxRange))
        {
            // Skip peds inside vehicles so drivers are not duplicated as pedestrians.
            if (ped == null || !ped.Exists() || ped.IsInVehicle() || ped.IsDead) continue;

            UpdateSector(sectors, ego, ped, 2);
        }

        return sectors;
    }

    /// <summary>
    /// Non-blockingly reads all pending JSON commands on UDP port 5006
    /// and applies them on the main game thread.
    /// </summary>
    /// <param name="vehicle">Current player vehicle (may be <c>null</c> when on foot).</param>
    private void PollCommands(Vehicle vehicle)
    {
        // Check Available > 0 before Receive so we never block the game loop.
        while (_udpReceiver.Available > 0)
        {
            try
            {
                IPEndPoint remoteEp = null;
                byte[] data = _udpReceiver.Receive(ref remoteEp);
                var command = _json.Deserialize<CommandPacket>(Encoding.UTF8.GetString(data));

                if (command == null || command.cmd == null) continue;

                switch (command.cmd)
                {
                    case "reset":
                        if (vehicle != null && command.x.HasValue && command.y.HasValue && command.z.HasValue)
                        {
                            vehicle.Position = new Vector3(command.x.Value, command.y.Value, command.z.Value);
                            if (command.heading.HasValue)
                            {
                                vehicle.Heading = command.heading.Value;
                            }

                            vehicle.PlaceOnGround();
                            vehicle.Velocity = Vector3.Zero;
                            vehicle.Repair();
                        }
                        break;
                    case "set_target_speed":
                        if (command.target_speed.HasValue)
                        {
                            _targetSpeed = command.target_speed.Value;
                        }
                        break;
                    case "set_gps":
                        if (command.gps_cmd.HasValue)
                        {
                            _gpsCmd = command.gps_cmd.Value;
                        }
                        break;
                    case "set_env":
                        if (!string.IsNullOrEmpty(command.weather) && Enum.TryParse(command.weather, true, out Weather weather))
                        {
                            World.SetWeatherTypeNow(weather);
                        }
                        if (command.hour.HasValue)
                        {
                            GTA.Chrono.GameClock.Hour = command.hour.Value;
                            GTA.Chrono.GameClock.Minute = 0;
                        }
                        if (command.pause_clock.HasValue)
                        {
                            GTA.Chrono.GameClock.IsPaused = command.pause_clock.Value;
                        }
                        if (command.traffic.HasValue)
                        {
                            _trafficDensity = command.traffic.Value;
                        }
                        if (command.peds.HasValue)
                        {
                            _pedDensity = command.peds.Value;
                        }
                        break;
                }
            }
            catch (Exception)
            {
                // Ignore malformed packets to keep the script running.
            }
        }
    }

    /// <summary>
    /// Applies configured traffic and pedestrian density multipliers.
    /// In GTA V these natives only take effect for the current frame (*_THIS_FRAME),
    /// so they must be called on every tick.
    /// </summary>
    private void ApplyDensityOverrides()
    {
        if (_trafficDensity >= 0f)
        {
            Function.Call(Hash.SET_VEHICLE_DENSITY_MULTIPLIER_THIS_FRAME, _trafficDensity);
            Function.Call(Hash.SET_RANDOM_VEHICLE_DENSITY_MULTIPLIER_THIS_FRAME, _trafficDensity);
            Function.Call(Hash.SET_PARKED_VEHICLE_DENSITY_MULTIPLIER_THIS_FRAME, _trafficDensity);
        }

        if (_pedDensity >= 0f)
        {
            Function.Call(Hash.SET_PED_DENSITY_MULTIPLIER_THIS_FRAME, _pedDensity);
            Function.Call(Hash.SET_SCENARIO_PED_DENSITY_MULTIPLIER_THIS_FRAME, _pedDensity);
        }
    }
}

/// <summary>
/// Represents the closest detection within a single angular radar sector.
/// Uses short field names to keep UDP JSON packets compact.
/// </summary>
public struct RadarSector
{
    /// <summary>Distance in meters (RadarMaxRange when the sector is empty).</summary>
    public float d;
    /// <summary>Relative closing speed in m/s (negative when approaching).</summary>
    public float v;
    /// <summary>Cosine of relative heading in [-1, 1].</summary>
    public float h;
    /// <summary>Entity type: 0 = empty, 1 = vehicle, 2 = pedestrian.</summary>
    public int t;
}

/// <summary>
/// Telemetry v1 packet serialized to JSON and sent to Python over UDP (port 5005).
/// </summary>
public class TelemetryPacket
{
    public long tick_id;
    public long timestamp_ms;
    public bool is_recording;
    public bool is_recovery;
    public float steer;
    public float throttle;
    public float brake;
    public bool handbrake;
    public float vel_forward;
    public float vel_right;
    public float yaw_rate;
    public float target_speed;
    public int gear;
    public int gps_cmd;
    public float pos_x;
    public float pos_y;
    public float pos_z;
    public float heading;
    public bool has_collided;
    public bool is_on_road;
    public float health;
    public RadarSector[] radar;
}

/// <summary>
/// Discrete JSON command received from Python over UDP (port 5006).
/// Nullable fields allow sending only the parameters that need to be updated.
/// </summary>
public class CommandPacket
{
    public string cmd;          // "set_env", "reset", "set_target_speed", "set_gps"
    public string weather;      // e.g. "ExtraSunny", "Clear", "Rain"
    public int? hour;           // 0..23
    public bool? pause_clock;
    public float? traffic;      // 0.0..1.0 (-1 to hand control back to the game)
    public float? peds;         // 0.0..1.0 (-1 to hand control back to the game)
    public float? target_speed; // m/s
    public int? gps_cmd;        // 0..4
    public float? x;            // coordinates for "reset"
    public float? y;
    public float? z;
    public float? heading;
}
