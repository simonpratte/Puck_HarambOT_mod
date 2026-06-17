using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

namespace GorillaMod
{
    // A "gorilla" that appears in overtime, charges a random player, knocks them flying, sits for
    // 10s, then charges another; on a tied OT end it fires a gunshot and fades away.
    //
    // Gameplay (movement + hits) runs on the SERVER (host): Puck physics are server-authoritative, so
    // when the host launches a player's Rigidbody every client sees the body fly. For the gorilla
    // MODEL there is no network prefab a plugin can register, so rather than spawning a networked
    // object the host streams the gorilla's transform to every client via CustomMessagingManager and
    // each client builds the same local model and eases it to match (Slice 2). The host builds the
    // model locally too. Every player needs the mod installed to see the gorilla.
    public class GorillaBehaviour : MonoBehaviour
    {
        // =====================================================================
        //  TUNABLES — every knob worth tweaking lives here, grouped by what it
        //  affects (gameplay feel first). The one exception is the gorilla's body
        //  proportions: those stay inline in BuildGorillaModel/AddArm, where each
        //  primitive is labeled, because pulling them up here would only make the
        //  shape harder to read and edit.
        // =====================================================================

        // ---- Charge & rhythm — how he hunts ---------------------------------
        private const float RestSeconds  = 10f;   // TIME BETWEEN HITS: how long he sits after a tackle before the next charge
        private const float ChargeSpeed  = 9f;    // m/s while charging a target
        private const float TurnSpeed    = 12f;   // how fast he swings to face the target
        private const float HitRange     = 1.8f;  // distance at which a charge connects
        private const float InitialDelay = 1.2f;  // beat after appearing before the very first charge
        private const float RescanDelay  = 1f;    // if there is no one to hit, how long before he looks again

        // ---- The hit — how hard he launches you -----------------------------
        private const float HitForce         = 13f;  // HIT FORCE: horizontal launch impulse (ForceMode.VelocityChange)
        private const float HitLift          = 5.5f; // upward component of the launch
        private const float HitContactHeight = 0.4f; // how high on the body the launch is applied (higher = more tumble)

        // ---- Arm-swing on a hit (local visual flourish) ---------------------
        // The host signals the instant with a reliable named message (HitMessage) and every machine plays
        // this same deterministic swing — the bones themselves are never streamed per-frame.
        private const float ArmSwingPeak = -165f; // how far the arms swing (deg about the shoulder; negative = up & over the front)
        private const float ArmSwingRise = 0.12f; // seconds to snap up
        private const float ArmSwingHold = 0.10f; // seconds held overhead
        private const float ArmSwingFall = 0.38f; // seconds to ease back down

        // ---- Arrival & exit -------------------------------------------------
        private const float SpawnDistance = 6f;    // how far from the pack he first appears
        private const float FootClearance = 1.33f; // root height above the ice so the feet sit on the surface
        private const float FadeSeconds   = 1.4f;  // how long the fade-out takes when he leaves
        private const float FadeShrinkTo  = 0.85f; // model shrinks to this fraction of its size as it fades
        private const float FadeRiseSpeed = 0.2f;  // m/s the body drifts upward while fading

        // ---- Look -----------------------------------------------------------
        private const float GorillaScale = 0.9f;   // master scale of the whole model
        private static readonly Color FurColor = new Color(0.12f, 0.11f, 0.11f); // near-black (off pure black so Lit shading still shows the form)

        // ---- Face mask — the printed cardboard cut-out worn on the head -----
        private const string MaskFile    = "gorilla_mask.png";
        private const float MaskCenterY  = 0.55f;  // height on the head
        private const float MaskCenterZ  = 0.96f;  // right at the muzzle tip (~0.96)
        private const float MaskWidth    = 0.72f;  // ~matches the image's portrait aspect
        private const float MaskHeight   = 0.94f;
        private const float MaskTiltX    = 0f;     // lean the card forward/back (degrees)

        // ---- Controls — summon / dismiss for testing ------------------------
        private const Key    TestKey     = Key.G;      // listen-server host only: G reads Keyboard.current, which is
                                                       // null on a headless dedicated server -> admins use ChatTrigger there
        private const string ChatTrigger = "!gorilla"; // admins type this in chat to toggle the gorilla (dedicated server)

        // ---- Networking — host streams the gorilla to clients (no net-prefab)
        private const string MoveMessage  = "GorillaMod_Move";
        private const string LeaveMessage = "GorillaMod_Leave";
        private const string HitMessage   = "GorillaMod_Hit";  // host -> clients: play the arm-swing on impact
        private const float BroadcastInterval = 0.05f; // transform-update period (0.05s = 20 Hz)
        private const float ClientInterpSpeed = 14f;   // how fast a client eases the model toward the stream

        // ---- Audio ----------------------------------------------------------
        private const int SampleRate = 44100;       // gunshot synthesis sample rate

        // ---- State ----------------------------------------------------------
        private enum GorillaState { Idle, Spawning, Charging, Resting, Leaving }

        private GorillaState state = GorillaState.Idle;
        private GameObject gorilla;                              // root of the local model
        private readonly List<Material> materials = new List<Material>();
        private PlayerBody targetBody;
        private PlayerBody lastVictim;
        private float restTimer;
        private float spawnTimer;
        private bool wasOvertime;

        private AudioClip gunshotClip;
        private AudioSource audioSource;
        private Texture2D maskTexture;

        // Slice 2 networking state
        private bool messagesRegistered;
        private float broadcastTimer;
        private bool clientHasState;            // a client has received at least one transform update
        private Vector3 clientTargetPos;
        private Quaternion clientTargetRot = Quaternion.identity;

        // Arm-swing animation state (host + clients; purely local — driven by the hit signal, not streamed)
        private Transform leftShoulder;
        private Transform rightShoulder;
        private bool armSwinging;
        private float armSwingTime;

        private static bool IsServer => NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;
        private static bool IsClient => NetworkManager.Singleton != null && NetworkManager.Singleton.IsConnectedClient && !NetworkManager.Singleton.IsServer;
        private bool IsActive => state == GorillaState.Spawning || state == GorillaState.Charging || state == GorillaState.Resting;

        // Headless dedicated server: no graphics device, so shaders/renderers (and audio output) are stripped by
        // "Dedicated Server Optimizations". This machine builds no visual/audio model — it only runs the AI and
        // streams the gorilla to clients, which render it. (A listen-server host has a device, so it renders normally.)
        private static bool IsHeadless => SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null;

        // ---- Unity lifecycle ------------------------------------------------
        private void Start()
        {
            gunshotClip = BuildGunshotClip();
            maskTexture = LoadMaskTexture();
            EventManager.AddEventListener("Event_Everyone_OnGameStateChanged", OnGameStateChanged);
            EventManager.AddEventListener("Event_Server_OnChatMessageReceived", OnChatMessageReceived);
        }

        private void OnDestroy()
        {
            EventManager.RemoveEventListener("Event_Everyone_OnGameStateChanged", OnGameStateChanged);
            EventManager.RemoveEventListener("Event_Server_OnChatMessageReceived", OnChatMessageReceived);
            NetworkManager nm = NetworkManager.Singleton;
            if (nm != null && nm.CustomMessagingManager != null && messagesRegistered)
            {
                nm.CustomMessagingManager.UnregisterNamedMessageHandler(MoveMessage);
                nm.CustomMessagingManager.UnregisterNamedMessageHandler(LeaveMessage);
                nm.CustomMessagingManager.UnregisterNamedMessageHandler(HitMessage);
            }
            DestroyGorilla();
            if (maskTexture != null)
            {
                Destroy(maskTexture);
                maskTexture = null;
            }
        }

        private void Update()
        {
            EnsureMessaging();
            HandleTestKey();
            if (IsServer)
            {
                TickServer();
                BroadcastState();
            }
            else if (IsClient)
            {
                TickClient();
            }
            else if (gorilla != null && state != GorillaState.Leaving)
            {
                // Session ended / not connected: don't leave a frozen gorilla behind.
                DestroyGorilla();
                state = GorillaState.Idle;
            }
            AnimateArms(); // local arm-swing flourish (host + clients); no-op until a hit triggers it
        }

        // Host: advance the AI state machine.
        private void TickServer()
        {
            switch (state)
            {
                case GorillaState.Spawning:
                    spawnTimer -= Time.deltaTime;
                    if (spawnTimer <= 0f)
                    {
                        AcquireTargetAndCharge();
                    }
                    break;
                case GorillaState.Charging:
                    TickCharging();
                    break;
                case GorillaState.Resting:
                    restTimer -= Time.deltaTime;
                    if (restTimer <= 0f)
                    {
                        AcquireTargetAndCharge();
                    }
                    break;
            }
        }

        // ---- Networking (Slice 2) ------------------------------------------
        // Register our two named-message handlers once networking is up; re-register if the session
        // restarts. There is no network prefab to spawn, so this stream is how the model reaches clients.
        private void EnsureMessaging()
        {
            NetworkManager nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsListening || nm.CustomMessagingManager == null)
            {
                messagesRegistered = false;
                return;
            }
            if (messagesRegistered)
            {
                return;
            }
            CustomMessagingManager cmm = nm.CustomMessagingManager;
            cmm.UnregisterNamedMessageHandler(MoveMessage); // harmless if not currently registered
            cmm.UnregisterNamedMessageHandler(LeaveMessage);
            cmm.UnregisterNamedMessageHandler(HitMessage);
            cmm.RegisterNamedMessageHandler(MoveMessage, OnMoveMessage);
            cmm.RegisterNamedMessageHandler(LeaveMessage, OnLeaveMessage);
            cmm.RegisterNamedMessageHandler(HitMessage, OnHitMessage);
            messagesRegistered = true;
        }

        // Host: throttle to BroadcastInterval and stream the gorilla's transform to all clients.
        private void BroadcastState()
        {
            if (!IsActive || gorilla == null)
            {
                return;
            }
            broadcastTimer -= Time.deltaTime;
            if (broadcastTimer > 0f)
            {
                return;
            }
            broadcastTimer = BroadcastInterval;
            CustomMessagingManager cmm = NetworkManager.Singleton?.CustomMessagingManager;
            if (cmm == null)
            {
                return;
            }
            Vector3 p = gorilla.transform.position;
            Quaternion q = gorilla.transform.rotation;
            float px = p.x, py = p.y, pz = p.z, qx = q.x, qy = q.y, qz = q.z, qw = q.w;
            using (FastBufferWriter writer = new FastBufferWriter(64, Allocator.Temp))
            {
                writer.WriteValueSafe(in px, default(FastBufferWriter.ForPrimitives));
                writer.WriteValueSafe(in py, default(FastBufferWriter.ForPrimitives));
                writer.WriteValueSafe(in pz, default(FastBufferWriter.ForPrimitives));
                writer.WriteValueSafe(in qx, default(FastBufferWriter.ForPrimitives));
                writer.WriteValueSafe(in qy, default(FastBufferWriter.ForPrimitives));
                writer.WriteValueSafe(in qz, default(FastBufferWriter.ForPrimitives));
                writer.WriteValueSafe(in qw, default(FastBufferWriter.ForPrimitives));
                cmm.SendNamedMessageToAll(MoveMessage, writer, NetworkDelivery.Unreliable);
            }
        }

        // Host: tell clients the gorilla is leaving (and whether to fire the gunshot).
        private void SendLeave(bool tied)
        {
            CustomMessagingManager cmm = NetworkManager.Singleton?.CustomMessagingManager;
            if (cmm == null)
            {
                return;
            }
            using (FastBufferWriter writer = new FastBufferWriter(8, Allocator.Temp))
            {
                writer.WriteValueSafe(in tied, default(FastBufferWriter.ForPrimitives));
                cmm.SendNamedMessageToAll(LeaveMessage, writer, NetworkDelivery.Reliable);
            }
        }

        // Host: tell every client the gorilla just connected, so they swing its arms in lockstep. A pure
        // trigger — the swing is deterministic and runs locally — but reliable so a dropped packet can't
        // skip the beat. (A tiny payload: some NGO builds dislike a zero-length named message.)
        private void SendHit()
        {
            CustomMessagingManager cmm = NetworkManager.Singleton?.CustomMessagingManager;
            if (cmm == null)
            {
                return;
            }
            using (FastBufferWriter writer = new FastBufferWriter(8, Allocator.Temp))
            {
                bool hit = true;
                writer.WriteValueSafe(in hit, default(FastBufferWriter.ForPrimitives));
                cmm.SendNamedMessageToAll(HitMessage, writer, NetworkDelivery.Reliable);
            }
        }

        // Client: receive a streamed transform; build the model on the first one, then ease toward it.
        private void OnMoveMessage(ulong senderClientId, FastBufferReader reader)
        {
            if (IsServer)
            {
                return; // the host drives its own model directly
            }
            reader.ReadValueSafe(out float px, default(FastBufferWriter.ForPrimitives));
            reader.ReadValueSafe(out float py, default(FastBufferWriter.ForPrimitives));
            reader.ReadValueSafe(out float pz, default(FastBufferWriter.ForPrimitives));
            reader.ReadValueSafe(out float qx, default(FastBufferWriter.ForPrimitives));
            reader.ReadValueSafe(out float qy, default(FastBufferWriter.ForPrimitives));
            reader.ReadValueSafe(out float qz, default(FastBufferWriter.ForPrimitives));
            reader.ReadValueSafe(out float qw, default(FastBufferWriter.ForPrimitives));
            clientTargetPos = new Vector3(px, py, pz);
            clientTargetRot = new Quaternion(qx, qy, qz, qw);
            if (gorilla == null)
            {
                gorilla = BuildGorillaModel(clientTargetPos);
                gorilla.transform.rotation = clientTargetRot;
                state = GorillaState.Charging; // any active state; the client never runs the AI
            }
            clientHasState = true;
        }

        // Client: the gorilla is leaving — play the gunshot if tied, then fade out locally.
        private void OnLeaveMessage(ulong senderClientId, FastBufferReader reader)
        {
            if (IsServer)
            {
                return;
            }
            reader.ReadValueSafe(out bool tied, default(FastBufferWriter.ForPrimitives));
            if (gorilla == null || state == GorillaState.Leaving)
            {
                return;
            }
            state = GorillaState.Leaving;
            if (tied)
            {
                PlayGunshot();
            }
            StartCoroutine(FadeAndDestroy());
        }

        // Client: the gorilla just connected with a player — swing its arms overhead locally.
        private void OnHitMessage(ulong senderClientId, FastBufferReader reader)
        {
            if (IsServer)
            {
                return; // the host triggers its own swing directly in DoHit
            }
            TriggerArmSwing();
        }

        // Client: ease the model toward the latest streamed transform.
        private void TickClient()
        {
            if (state == GorillaState.Leaving || !clientHasState || gorilla == null)
            {
                return;
            }
            float t = 1f - Mathf.Exp(-ClientInterpSpeed * Time.deltaTime);
            gorilla.transform.position = Vector3.Lerp(gorilla.transform.position, clientTargetPos, t);
            gorilla.transform.rotation = Quaternion.Slerp(gorilla.transform.rotation, clientTargetRot, t);
        }

        // ---- Arm-swing animation -------------------------------------------
        // Runs every frame on host and clients; does nothing until a hit triggers it. It then rotates both
        // shoulder pivots about their local X — a fast snap up, a brief hold overhead, then an eased settle
        // back to the knuckle-rest. Deterministic, so every machine matches without streaming the bones.
        private void TriggerArmSwing()
        {
            armSwinging = true;
            armSwingTime = 0f;
        }

        private void AnimateArms()
        {
            if (!armSwinging)
            {
                return;
            }
            if (leftShoulder == null || rightShoulder == null)
            {
                armSwinging = false; // nothing to animate (e.g. headless server) — drop the request
                return;
            }
            armSwingTime += Time.deltaTime;
            float angle = ArmSwingAngle(armSwingTime);
            if (armSwingTime >= ArmSwingRise + ArmSwingHold + ArmSwingFall)
            {
                armSwinging = false;
                angle = 0f; // land exactly back on the rest pose
            }
            Quaternion rot = Quaternion.Euler(angle, 0f, 0f);
            leftShoulder.localRotation = rot;
            rightShoulder.localRotation = rot;
        }

        // The swing angle (degrees about a shoulder pivot's local X) at time t into the motion.
        private static float ArmSwingAngle(float t)
        {
            if (t < ArmSwingRise)
            {
                float k = t / ArmSwingRise;
                k = 1f - (1f - k) * (1f - k); // ease-out: a quick snap up
                return Mathf.Lerp(0f, ArmSwingPeak, k);
            }
            t -= ArmSwingRise;
            if (t < ArmSwingHold)
            {
                return ArmSwingPeak; // hold at the top
            }
            t -= ArmSwingHold;
            float f = Mathf.Clamp01(t / ArmSwingFall);
            f = f * f * (3f - 2f * f); // smoothstep settle
            return Mathf.Lerp(ArmSwingPeak, 0f, f);
        }

        // ---- Overtime triggers ---------------------------------------------
        private void OnGameStateChanged(Dictionary<string, object> message)
        {
            if (!IsServer)
            {
                return; // gameplay is host-authoritative; non-hosts do nothing in Slice 1
            }
            object newValue;
            if (!message.TryGetValue("newGameState", out newValue) || !(newValue is GameState))
            {
                return;
            }
            GameState s = (GameState)newValue;

            // Entering overtime -> the gorilla arrives.
            if (s.IsOvertime && !wasOvertime && state == GorillaState.Idle)
            {
                SpawnGorilla();
            }
            // Overtime wrapping up while the gorilla is on the ice: a goal ends it (not tied -> just
            // leave), the clock expiring leaves it tied (-> gunshot). The game can either drop the
            // IsOvertime flag or jump straight to GameOver/PostGame, so handle both. Intermission is
            // NOT an end (it can sit between multiple OT periods).
            else if (IsActive && (s.Phase == GamePhase.GameOver || s.Phase == GamePhase.PostGame
                                   || (wasOvertime && !s.IsOvertime)))
            {
                BeginExit(s.BlueScore == s.RedScore);
            }

            wasOvertime = s.IsOvertime;
        }

        // ---- Manual test triggers ------------------------------------------
        // The G key only works on a listen-server host: a dedicated server is headless, so Keyboard.current is
        // null there and this is a no-op. On a dedicated server, admins use the !gorilla chat command below.
        private void HandleTestKey()
        {
            if (Keyboard.current == null || !Keyboard.current[TestKey].wasPressedThisFrame)
            {
                return;
            }
            if (!IsServer)
            {
                Debug.Log("[GorillaMod] Test key ignored: the gorilla only runs on the host/server.");
                return;
            }
            ToggleGorilla();
        }

        // Admins type "!gorilla" in chat to summon/dismiss the gorilla. This is the dedicated-server path, since
        // the G key can't fire headless. It rides Puck's chat pipeline as a plain message (not a "/command"), so
        // the game never answers "Unknown command". Server-only.
        private void OnChatMessageReceived(Dictionary<string, object> message)
        {
            if (!IsServer)
            {
                return;
            }
            object value;
            if (!message.TryGetValue("chatMessage", out value) || !(value is ChatMessage))
            {
                return;
            }
            ChatMessage chat = (ChatMessage)value;
            if (chat.Content.ToString().Trim().ToLowerInvariant() != ChatTrigger)
            {
                return;
            }
            // Public server: only listed admins (admin_steam_ids.json) may summon the gorilla.
            if (!chat.SteamID.HasValue || AdminManager.Instance == null
                || !AdminManager.Instance.IsSteamIdAdmin(chat.SteamID.Value.ToString()))
            {
                return; // silently ignore non-admins
            }
            bool spawned = ToggleGorilla();
            Announce(spawned ? "The gorilla enters the ice!" : "The gorilla leaves the ice.");
        }

        // Spawn the gorilla if idle, dismiss it (no gunshot) if it's already out. Returns true if it spawned.
        // Shared by the G test key and the !gorilla chat command.
        private bool ToggleGorilla()
        {
            if (IsActive)
            {
                BeginExit(false); // manual toggle off, no gunshot
                return false;
            }
            if (state == GorillaState.Idle)
            {
                SpawnGorilla();
                return true;
            }
            return false; // mid-spawn / leaving: ignore
        }

        // Broadcast a system line to everyone and log it server-side (so it shows in the server console too).
        private static void Announce(string text)
        {
            ChatManager chatManager = ChatManager.Instance;
            if (chatManager != null)
            {
                chatManager.Server_BroadcastChatMessage(text, "#f1c40f");
            }
            Debug.Log("[GorillaMod] " + text);
        }

        // ---- Behaviour ------------------------------------------------------
        private void SpawnGorilla()
        {
            DestroyGorilla();
            gorilla = BuildGorillaModel(ChooseSpawnPosition());
            targetBody = null;
            lastVictim = null;
            spawnTimer = InitialDelay;
            state = GorillaState.Spawning;
            Debug.Log("[GorillaMod] The gorilla has entered the ice.");
        }

        private Vector3 ChooseSpawnPosition()
        {
            Vector3 spot = new Vector3(0f, 2f, 0f);
            List<PlayerBody> players = GetTargetablePlayers();
            if (players.Count > 0)
            {
                Vector3 centroid = Vector3.zero;
                foreach (PlayerBody body in players)
                {
                    centroid += body.transform.position;
                }
                centroid /= players.Count;
                spot = centroid + new Vector3(0f, 0f, SpawnDistance); // a few metres off the pack
            }
            // Drop onto the ice so the model stands on the surface instead of clipping through it.
            return new Vector3(spot.x, GroundHeightAt(spot) + FootClearance, spot.z);
        }

        // Finds the ice height to stand the gorilla on. Prefer the puck: it rests on the ice and is
        // exactly the reference height we want. Fall back to a downward raycast, then to the given y.
        private static float GroundHeightAt(Vector3 worldPos)
        {
            PuckManager puckManager = PuckManager.Instance;
            if (puckManager != null)
            {
                Puck puck = puckManager.GetPuck();
                if (puck != null)
                {
                    return puck.transform.position.y;
                }
            }
            Vector3 origin = new Vector3(worldPos.x, worldPos.y + 5f, worldPos.z);
            int mask = ~LayerMask.GetMask("Player"); // don't land on a skater's head
            RaycastHit hit;
            if (Physics.Raycast(origin, Vector3.down, out hit, 40f, mask, QueryTriggerInteraction.Ignore))
            {
                return hit.point.y;
            }
            return worldPos.y; // last resort
        }

        private void AcquireTargetAndCharge()
        {
            targetBody = PickTarget();
            if (targetBody == null)
            {
                // No one to charge yet; wait a beat and look again.
                state = GorillaState.Resting;
                restTimer = RescanDelay;
                return;
            }
            state = GorillaState.Charging;
        }

        private void TickCharging()
        {
            if (gorilla == null)
            {
                return;
            }
            if (targetBody == null || targetBody.Rigidbody == null)
            {
                AcquireTargetAndCharge();
                return;
            }
            Vector3 gp = gorilla.transform.position;
            Vector3 tp = targetBody.transform.position;
            Vector3 flatDir = new Vector3(tp.x - gp.x, 0f, tp.z - gp.z);

            if (flatDir.sqrMagnitude > 0.0001f)
            {
                Quaternion want = Quaternion.LookRotation(flatDir.normalized, Vector3.up);
                gorilla.transform.rotation = Quaternion.Slerp(gorilla.transform.rotation, want, Time.deltaTime * TurnSpeed);
            }

            if (flatDir.magnitude <= HitRange)
            {
                DoHit(targetBody);
                return;
            }

            // Charge toward the target, keeping our own height.
            Vector3 goal = new Vector3(tp.x, gp.y, tp.z);
            gorilla.transform.position = Vector3.MoveTowards(gp, goal, ChargeSpeed * Time.deltaTime);
        }

        private void DoHit(PlayerBody body)
        {
            Vector3 dir = new Vector3(body.transform.position.x - gorilla.transform.position.x, 0f,
                                      body.transform.position.z - gorilla.transform.position.z);
            dir = dir.sqrMagnitude < 0.0001f ? gorilla.transform.forward : dir.normalized;
            Vector3 impulse = dir * HitForce + Vector3.up * HitLift;

            // Same recipe the game's own body-check uses (PlayerBody.OnCollisionEnter): break their
            // balance, then launch the body. Server-authoritative, so every client sees the flight.
            body.OnSlip();
            body.Rigidbody.AddForceAtPosition(impulse, body.Rigidbody.worldCenterOfMass + Vector3.up * HitContactHeight, ForceMode.VelocityChange);

            // Both arms swing overhead at the instant of impact — the host plays it locally; clients get
            // the same swing off the Hit message so everyone sees it (the bones themselves aren't streamed).
            SendHit();
            TriggerArmSwing();

            lastVictim = body;
            targetBody = null;
            restTimer = RestSeconds;
            state = GorillaState.Resting;
            Debug.Log("[GorillaMod] The gorilla connected. Sitting for " + RestSeconds + "s.");
        }

        private void BeginExit(bool tied)
        {
            if (gorilla == null)
            {
                state = GorillaState.Idle;
                return;
            }
            if (state == GorillaState.Leaving)
            {
                return;
            }
            state = GorillaState.Leaving;
            targetBody = null;
            SendLeave(tied); // tell clients to fade out (and gunshot) in lockstep
            if (tied)
            {
                PlayGunshot();
                Debug.Log("[GorillaMod] OT ended tied — gunshot. The gorilla fades away.");
            }
            else
            {
                Debug.Log("[GorillaMod] The gorilla fades away.");
            }
            StartCoroutine(FadeAndDestroy());
        }

        private IEnumerator FadeAndDestroy()
        {
            float t = 0f;
            Vector3 baseScale = gorilla != null ? gorilla.transform.localScale : Vector3.one;
            foreach (Material m in materials)
            {
                MakeTransparent(m); // enable alpha blending so the fade is visible
            }
            while (t < FadeSeconds && gorilla != null)
            {
                t += Time.deltaTime;
                float k = Mathf.Clamp01(t / FadeSeconds);
                SetAlpha(1f - k);
                gorilla.transform.localScale = baseScale * Mathf.Lerp(1f, FadeShrinkTo, k);
                gorilla.transform.position += Vector3.up * (Time.deltaTime * FadeRiseSpeed);
                yield return null;
            }
            DestroyGorilla();
            state = GorillaState.Idle;
        }

        private List<PlayerBody> GetTargetablePlayers()
        {
            List<PlayerBody> result = new List<PlayerBody>();
            PlayerManager pm = PlayerManager.Instance;
            if (pm == null)
            {
                return result;
            }
            foreach (Player player in pm.GetSpawnedPlayers())
            {
                if (player != null && player.PlayerBody != null && player.PlayerBody.Rigidbody != null)
                {
                    result.Add(player.PlayerBody);
                }
            }
            return result;
        }

        private PlayerBody PickTarget()
        {
            List<PlayerBody> bodies = GetTargetablePlayers();
            if (bodies.Count == 0)
            {
                return null;
            }
            // Prefer someone new if we have a choice, so it doesn't pummel the same player forever.
            if (bodies.Count > 1 && lastVictim != null)
            {
                bodies.Remove(lastVictim);
            }
            return bodies[UnityEngine.Random.Range(0, bodies.Count)];
        }

        // ---- Model ----------------------------------------------------------
        // A stylized hunched ape built from Unity primitives. Colliders are stripped (hits are
        // scripted, not physical) and a URP material is assigned so the parts don't render magenta.
        private GameObject BuildGorillaModel(Vector3 position)
        {
            GameObject root = new GameObject("Gorilla");
            root.transform.position = position;
            root.transform.localScale = Vector3.one * GorillaScale;

            // On a headless server there are no shaders/renderers (see IsHeadless): the gorilla needs only its
            // transform for the AI and the transform stream, so skip building the (unrenderable) body here.
            if (IsHeadless)
            {
                return root;
            }

            materials.Clear();
            Material fur = MakeMaterial(FurColor, 0.08f);
            materials.Add(fur);

            // Faces +z (the charge direction). A hunched, all-black knuckle-walker: barrel chest,
            // long arms reaching forward to fists on the ice, short bent legs, and a low head wearing
            // a printed gorilla-face mask (see AddMask).
            // core mass
            AddPart(root, PrimitiveType.Sphere, fur, new Vector3(0f, -0.50f, -0.05f), new Vector3(1.00f, 0.80f, 0.95f), Vector3.zero); // hips / belly
            AddPart(root, PrimitiveType.Sphere, fur, new Vector3(0f,  0.12f,  0.08f), new Vector3(1.28f, 1.04f, 1.14f), Vector3.zero); // barrel chest
            // shoulders
            AddPart(root, PrimitiveType.Sphere, fur, new Vector3(-0.72f, 0.34f, 0.02f), new Vector3(0.62f, 0.62f, 0.62f), Vector3.zero);
            AddPart(root, PrimitiveType.Sphere, fur, new Vector3( 0.72f, 0.34f, 0.02f), new Vector3(0.62f, 0.62f, 0.62f), Vector3.zero);
            // head: a black skull with a brow ridge + muzzle (so it has shape from the side), wearing
            // the printed gorilla-face mask card on the very front
            AddPart(root, PrimitiveType.Sphere, fur, new Vector3(0f, 0.55f, 0.44f), new Vector3(0.66f, 0.64f, 0.66f), Vector3.zero); // skull
            AddPart(root, PrimitiveType.Cube,   fur, new Vector3(0f, 0.62f, 0.70f), new Vector3(0.58f, 0.18f, 0.22f), Vector3.zero); // brow ridge
            AddPart(root, PrimitiveType.Sphere, fur, new Vector3(0f, 0.44f, 0.72f), new Vector3(0.52f, 0.44f, 0.48f), Vector3.zero); // muzzle
            AddMask(root);
            // arms grouped under shoulder pivots so they can swing overhead on a hit (see AnimateArms).
            // At rest the pivot is identity and the arm hangs knuckle-forward on the ice, exactly as before.
            leftShoulder = AddArm(root, fur, new Vector3(-0.70f, 0.40f, 0.04f), -1f);
            rightShoulder = AddArm(root, fur, new Vector3( 0.70f, 0.40f, 0.04f),  1f);
            // legs: short, bent, tucked under
            AddBone(root, fur, new Vector3(-0.34f, -0.55f, -0.02f), new Vector3(-0.42f, -1.30f, 0.22f), 0.24f);
            AddBone(root, fur, new Vector3( 0.34f, -0.55f, -0.02f), new Vector3( 0.42f, -1.30f, 0.22f), 0.24f);
            AddPart(root, PrimitiveType.Sphere, fur, new Vector3(-0.42f, -1.34f, 0.30f), new Vector3(0.44f, 0.32f, 0.60f), Vector3.zero); // foot
            AddPart(root, PrimitiveType.Sphere, fur, new Vector3( 0.42f, -1.34f, 0.30f), new Vector3(0.44f, 0.32f, 0.60f), Vector3.zero); // foot
            return root;
        }

        private static void AddPart(GameObject root, PrimitiveType type, Material material, Vector3 localPos, Vector3 localScale, Vector3 localEuler)
        {
            GameObject part = GameObject.CreatePrimitive(type);
            Collider collider = part.GetComponent<Collider>();
            if (collider != null)
            {
                Destroy(collider); // scripted hits only — no stray physics on networked players
            }
            part.transform.SetParent(root.transform, false);
            part.transform.localPosition = localPos;
            part.transform.localScale = localScale;
            part.transform.localRotation = Quaternion.Euler(localEuler);
            MeshRenderer renderer = part.GetComponent<MeshRenderer>();
            if (renderer != null)
            {
                renderer.sharedMaterial = material;
                renderer.shadowCastingMode = ShadowCastingMode.Off;
                renderer.receiveShadows = false;
            }
        }

        // Places a capsule spanning start->end (a limb segment), so I can describe arms/legs by their
        // endpoints instead of guessing Euler angles. The capsule's long axis is local +Y.
        private static void AddBone(GameObject root, Material material, Vector3 start, Vector3 end, float radius)
        {
            GameObject bone = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            Collider collider = bone.GetComponent<Collider>();
            if (collider != null)
            {
                Destroy(collider);
            }
            Vector3 dir = end - start;
            float len = dir.magnitude;
            bone.transform.SetParent(root.transform, false);
            bone.transform.localPosition = (start + end) * 0.5f;
            bone.transform.localRotation = len > 1e-4f ? Quaternion.FromToRotation(Vector3.up, dir / len) : Quaternion.identity;
            bone.transform.localScale = new Vector3(radius * 2f, Mathf.Max(len * 0.5f, radius), radius * 2f);
            MeshRenderer renderer = bone.GetComponent<MeshRenderer>();
            if (renderer != null)
            {
                renderer.sharedMaterial = material;
                renderer.shadowCastingMode = ShadowCastingMode.Off;
                renderer.receiveShadows = false;
            }
        }

        // Builds one arm — an upper-arm capsule plus a fist — under a shoulder pivot placed at `shoulder`
        // (root-local). The pivot rests at identity so the arm hangs knuckle-forward exactly as the old
        // fixed arms did; AnimateArms rotates the pivot about local X to swing it overhead. side: -1 left, +1 right.
        private static Transform AddArm(GameObject root, Material fur, Vector3 shoulder, float side)
        {
            GameObject pivot = new GameObject(side < 0f ? "ArmPivotL" : "ArmPivotR");
            pivot.transform.SetParent(root.transform, false);
            pivot.transform.localPosition = shoulder;
            pivot.transform.localRotation = Quaternion.identity;
            // Endpoints are relative to the pivot (the old absolute fist sat at shoulder + these offsets).
            AddBone(pivot, fur, Vector3.zero, new Vector3(side * 0.12f, -1.58f, 0.62f), 0.20f);
            AddPart(pivot, PrimitiveType.Sphere, fur, new Vector3(side * 0.12f, -1.60f, 0.66f), new Vector3(0.48f, 0.42f, 0.52f), Vector3.zero); // fist
            return pivot.transform;
        }

        // A flat quad on the front of the head showing the printed gorilla-face image — a cardboard
        // cut-out worn as a mask. The image's white background is knocked out to alpha so the card's
        // outline is the head, not a white rectangle.
        private void AddMask(GameObject root)
        {
            if (maskTexture == null)
            {
                return; // image missing — leave the plain black head
            }
            Material maskMat = MakeMaskMaterial(maskTexture);
            materials.Add(maskMat); // fades out with the rest on exit

            GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            Collider collider = quad.GetComponent<Collider>();
            if (collider != null)
            {
                Destroy(collider);
            }
            quad.transform.SetParent(root.transform, false);
            quad.transform.localPosition = new Vector3(0f, MaskCenterY, MaskCenterZ);
            quad.transform.localRotation = Quaternion.Euler(MaskTiltX, 180f, 0f); // textured face toward +z
            quad.transform.localScale = new Vector3(MaskWidth, MaskHeight, 1f);
            MeshRenderer renderer = quad.GetComponent<MeshRenderer>();
            if (renderer != null)
            {
                renderer.sharedMaterial = maskMat;
                renderer.shadowCastingMode = ShadowCastingMode.Off;
                renderer.receiveShadows = false;
            }
        }

        // Loads the mask PNG deployed next to the DLL. The image already has a keyed-out (transparent)
        // background, so we just decode it and let the alpha-blended material honour that alpha.
        private static Texture2D LoadMaskTexture()
        {
            try
            {
                string dir = Path.GetDirectoryName(typeof(GorillaBehaviour).Assembly.Location);
                string path = Path.Combine(dir, MaskFile);
                if (!File.Exists(path))
                {
                    Debug.LogWarning("[GorillaMod] Mask image not found at " + path + " — using a plain black head.");
                    return null;
                }
                Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                // Call LoadImage via reflection: its ReadOnlySpan<byte> overload can't be bound on
                // net4.8 (CS0518 at compile time), and reflection skips overload resolution entirely.
                MethodInfo loadImage = typeof(ImageConversion).GetMethod("LoadImage",
                    new[] { typeof(Texture2D), typeof(byte[]), typeof(bool) });
                if (loadImage == null || !(bool)loadImage.Invoke(null, new object[] { tex, File.ReadAllBytes(path), false }))
                {
                    Debug.LogWarning("[GorillaMod] Failed to decode mask image.");
                    return null;
                }
                tex.wrapMode = TextureWrapMode.Clamp;
                return tex;
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[GorillaMod] Failed to load mask image: " + exception.Message);
                return null;
            }
        }

        // Unlit + alpha-blended, using the same transparent config the fade-out uses (known to work
        // at runtime on this URP build, unlike the alpha-clip path). The printed face shows flat like
        // cardboard; the PNG's already-transparent background blends away to nothing. Double-sided.
        private static Material MakeMaskMaterial(Texture2D tex)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null)
            {
                shader = Shader.Find("Sprites/Default");
            }
            Material m = new Material(shader);
            m.mainTexture = tex;
            if (m.HasProperty("_BaseMap"))
            {
                m.SetTexture("_BaseMap", tex);
            }
            m.color = Color.white;
            if (m.HasProperty("_BaseColor"))
            {
                m.SetColor("_BaseColor", Color.white);
            }
            if (m.HasProperty("_Cull"))
            {
                m.SetFloat("_Cull", 0f); // double-sided
            }
            MakeTransparent(m); // proven alpha-blend setup (RenderType / queue / blend / keywords)
            return m;
        }

        private void SetAlpha(float a)
        {
            foreach (Material m in materials)
            {
                if (m == null)
                {
                    continue;
                }
                Color c = m.color;
                c.a = a;
                m.color = c;
                if (m.HasProperty("_BaseColor"))
                {
                    Color bc = m.GetColor("_BaseColor");
                    bc.a = a;
                    m.SetColor("_BaseColor", bc);
                }
            }
        }

        private void DestroyGorilla()
        {
            if (gorilla != null)
            {
                Destroy(gorilla);
                gorilla = null;
            }
            foreach (Material m in materials)
            {
                if (m != null)
                {
                    Destroy(m);
                }
            }
            materials.Clear();
            targetBody = null;
            clientHasState = false;
            broadcastTimer = 0f;
            leftShoulder = null;
            rightShoulder = null;
            armSwinging = false;
        }

        // Puck renders with URP, so a default primitive material shows up magenta. Use the URP Lit
        // shader (so the gorilla is shaded and its shapes read, rather than a flat black silhouette).
        // It stays OPAQUE during play for correct depth sorting; MakeTransparent flips it to alpha
        // blending only for the fade-out.
        private static Material MakeMaterial(Color color, float smoothness)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null)
            {
                shader = Shader.Find("Universal Render Pipeline/Unlit");
            }
            if (shader == null)
            {
                shader = Shader.Find("Sprites/Default");
            }
            Material m = new Material(shader);
            m.color = color;
            if (m.HasProperty("_BaseColor"))
            {
                m.SetColor("_BaseColor", color);
            }
            if (m.HasProperty("_Smoothness"))
            {
                m.SetFloat("_Smoothness", smoothness); // matte fur, not glossy
            }
            if (m.HasProperty("_Metallic"))
            {
                m.SetFloat("_Metallic", 0f);
            }
            return m;
        }

        // Flip a URP material from opaque to alpha-blended so we can fade the gorilla out on exit.
        private static void MakeTransparent(Material m)
        {
            if (m == null)
            {
                return;
            }
            m.SetOverrideTag("RenderType", "Transparent");
            if (m.HasProperty("_Surface"))
            {
                m.SetFloat("_Surface", 1f); // URP: 0 = opaque, 1 = transparent
            }
            if (m.HasProperty("_Blend"))
            {
                m.SetFloat("_Blend", 0f); // alpha blend
            }
            if (m.HasProperty("_SrcBlend"))
            {
                m.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            }
            if (m.HasProperty("_DstBlend"))
            {
                m.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            }
            if (m.HasProperty("_ZWrite"))
            {
                m.SetInt("_ZWrite", 0);
            }
            m.DisableKeyword("_SURFACE_TYPE_OPAQUE");
            m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            m.DisableKeyword("_ALPHATEST_ON"); // let the mask card fade smoothly instead of hard-clipping
            if (m.HasProperty("_AlphaClip"))
            {
                m.SetFloat("_AlphaClip", 0f);
            }
            m.renderQueue = (int)RenderQueue.Transparent;
        }

        // ---- Audio (gunshot) ------------------------------------------------
        // Reuses the Final10Countdown approach: synthesize PCM, feed it through a streaming clip
        // (AudioClip.SetData is unusable from net4.8), and route it to the Master mixer group so it
        // respects the master volume but isn't buried in the quiet UI sub-mix.
        private void PlayGunshot()
        {
            // A headless server has no audio output; clients play the gunshot themselves on the "leave" message.
            if (IsHeadless || gunshotClip == null)
            {
                return;
            }
            GetAudioSource().PlayOneShot(gunshotClip, 1f);
        }

        private AudioSource GetAudioSource()
        {
            if (audioSource == null)
            {
                audioSource = gameObject.AddComponent<AudioSource>();
                audioSource.playOnAwake = false;
                audioSource.spatialBlend = 0f;
                audioSource.volume = 1f;
                audioSource.outputAudioMixerGroup = ResolveMasterMixerGroup();
            }
            return audioSource;
        }

        private static AudioMixerGroup ResolveMasterMixerGroup()
        {
            try
            {
                AudioManager audioManager = AudioManager.Instance;
                if (audioManager == null)
                {
                    return null;
                }
                FieldInfo field = typeof(AudioManager).GetField("mixer", BindingFlags.Instance | BindingFlags.NonPublic);
                AudioMixer mixer = field?.GetValue(audioManager) as AudioMixer;
                if (mixer == null)
                {
                    return null;
                }
                AudioMixerGroup[] groups = mixer.FindMatchingGroups(string.Empty);
                foreach (AudioMixerGroup group in groups)
                {
                    if (group != null && group.name.IndexOf("Master", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return group;
                    }
                }
                return groups.Length > 0 ? groups[0] : null;
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[GorillaMod] Could not resolve master mixer group: " + exception.Message);
                return null;
            }
        }

        private static AudioClip BuildGunshotClip()
        {
            const float duration = 0.5f;
            int n = (int)(SampleRate * duration);
            float[] s = new float[n];
            System.Random rng = new System.Random(20260613);
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / SampleRate;
                float crack = (float)(rng.NextDouble() * 2.0 - 1.0) * Mathf.Exp(-t / 0.03f); // sharp transient
                float boom = Mathf.Sin(2f * Mathf.PI * 70f * t) * Mathf.Exp(-t / 0.18f);      // low body
                float thump = Mathf.Sin(2f * Mathf.PI * 140f * t) * Mathf.Exp(-t / 0.10f);    // mid punch
                s[i] = crack * 0.9f + boom * 0.7f + thump * 0.4f;
            }
            Maximize(s);
            return MakeStreamingClip("GorillaGunshot", s, SampleRate, 1);
        }

        // Normalize to near-full scale, then soft-limit (tanh) so the report is loud and punchy.
        private static void Maximize(float[] s)
        {
            float peak = 0f;
            for (int i = 0; i < s.Length; i++)
            {
                float a = Mathf.Abs(s[i]);
                if (a > peak)
                {
                    peak = a;
                }
            }
            if (peak <= 1e-5f)
            {
                return;
            }
            float gain = 0.98f / peak;
            const float drive = 2.5f;
            float norm = (float)Math.Tanh(drive);
            for (int i = 0; i < s.Length; i++)
            {
                s[i] = (float)Math.Tanh(drive * s[i] * gain) / norm;
            }
        }

        private static AudioClip MakeStreamingClip(string name, float[] samples, int sampleRate, int channels)
        {
            int readPosition = 0;
            int lengthSamples = samples.Length / channels;
            return AudioClip.Create(name, lengthSamples, channels, sampleRate, false,
                delegate (float[] data)
                {
                    for (int i = 0; i < data.Length; i++)
                    {
                        data[i] = readPosition + i < samples.Length ? samples[readPosition + i] : 0f;
                    }
                    readPosition += data.Length;
                },
                delegate (int newPosition)
                {
                    readPosition = newPosition * channels;
                });
        }
    }
}
