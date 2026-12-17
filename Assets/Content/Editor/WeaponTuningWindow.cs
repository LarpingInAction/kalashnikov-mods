// Weapon Tuning (Recon SDK, Unity 5.3): menu Reconstruction > Weapon Tuning.
// Assembles a ported weapon in a preview scene (model + its part prefabs on their slots, rotated (90, 0, 0) like the
// game does) and plays its clips with the alpha's first-person hands posed the way the game poses them
// (Player.method_50/55): the left hand on weapon_L_IK_marker, blended onto the handguard's grip pose (GripPose,
// Common, the deepest) while weapon_L_hand_marker sits on the IK marker; the right hand on weapon_R_IK_marker;
// arms by two-bone IK with the forearm twist spread like TwistRelax; fingers from the clip (left: blended to the grip
// pose's while on it).
//
// Three tasks:
//   Sights     the model's aim_camera (iron-sight ADS), with a live sight picture;
//   Idle grip  how the hands hold the gun at rest, in every animation but only while the hand is on its grip: left
//              the handguard's grip pose (the game blends onto it by itself), right one change weighted by how near the
//              hand's IK marker is to its idle spot (WeaponAnim.OnGrip);
//   Animations layers of keyed hand poses on an animation (e.g. the left hand on the mag in a mag check): between keys
//              the change moves smoothly; it is kept in the hand's own frame, so a hand put on the mag stays on it.
// Save writes <weapon>.tuning.json next to the model prefab: static changes (records, also written into the prefabs
// and re-applied before every batch Build Mod) and animation edits (animLayers / animOffsets, written into the built
// clips by Tools/port08/anim_tune.py apply). Build & install: Build Mod -> clip transplant -> animation edits -> zip ->
// the server's Mods folder.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Reconstruction.ModdingSdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Reconstruction.EditorTools
{
	public sealed class WeaponTuningWindow : EditorWindow
	{
		private const string PreviewRootName = "WeaponTuningPreview";
		private const string MagClips = "_mag_|_check_[0-9]";
		private const float GripRange = 0.1f; // Player.float_12
		private const int GizmoGrip = 2, GizmoMagazine = 3;
		private const string Magazine = "mod_magazine";

		private enum Task
		{
			Sights,
			RightHand,
			LeftHand,
			Reloads
		}

		private static readonly string[] TaskNames = { "Sights", "Idle grip", "Animations" };
		private static readonly string[] FingerNames = { "Thumb", "Index", "Middle", "Ring", "Pinky" };
		private static readonly string[] AxisNames = { "X", "Y", "Z" };
		private static readonly float[] Speeds = { 0.1f, 0.25f, 0.5f, 1f };
		private static readonly string[] SpeedNames = { "0.1x", "0.25x", "0.5x", "1x" };
		private static readonly string[] StepNames = { "0.5 mm", "1 mm", "2 mm", "5 mm" };
		private static readonly float[] Steps = { 0.0005f, 0.001f, 0.002f, 0.005f };
		private static readonly string[] ScopeNames = { "This animation", "All mag animations", "All animations" };

		// friendly names for the clips people fix most, in this order at the top of the list
		private static readonly string[][] Friendly =
		{
			new[] { "mag_out_0", "Mag out" }, new[] { "mag_in_0", "Mag in" }, new[] { "check_0", "Mag check" },
			new[] { "reload_charge_0", "Reload, empty (charging)" }, new[] { "check_chamber", "Chamber check" },
			new[] { "idle_armed", "Idle" }, new[] { "hands_in", "Draw" }, new[] { "hands_out", "Holster" },
			new[] { "firemode_0", "Fire mode switch" }, new[] { "look", "Inspect" }, new[] { "jam", "Jam" }
		};

		// ------------------------------------------------------------------------------------------------ types

		private sealed class Instance
		{
			public string Prefab;
			public GameObject Root;
		}

		private sealed class Finger
		{
			public List<Transform> Chain = new List<Transform>();
		}

		private sealed class HandPose
		{
			public Transform Palm;
			public Finger[] Fingers = new Finger[5];
			public bool Common;
		}

		private sealed class Sample
		{
			public Pose Raw;
			public bool HasP, HasR;
		}

		private struct Pose
		{
			public Vector3 P;
			public Quaternion R;

			public Pose(Vector3 p, Quaternion r)
			{
				P = p;
				R = r;
			}
		}

		private sealed class Arm
		{
			public Transform Upper, Fore, Palm, Ik, HandMarker;
			public Transform[] Hand; // palm + children, HandPoser's order
			public HandPose Pose;
			public float GripWeight;
			public Pose PalmShown; // world, after RefreshPose (a direct move of the palm bone is turned into a hand move)
		}

		// ------------------------------------------------------------------------------------------------ state

		private string[] files = new string[0];
		private int fileIndex;
		private string filePath;
		private WeaponTuningFile file;
		private bool dirty;
		private Task task = Task.RightHand;
		private bool showSettings;
		private Vector2 scroll;
		private string status = "";
		private MessageType statusType = MessageType.Info;

		private readonly List<Instance> instances = new List<Instance>();
		private Transform model, aim, weaponFrame, fireport, gameCamera;
		private readonly List<HandPose> grips = new List<HandPose>();
		private HandPose activeGrip;
		private readonly Arm[] arms = new Arm[2];
		private readonly Dictionary<string, Transform> modelPaths = new Dictionary<string, Transform>();
		private readonly Dictionary<Transform, Pose> rest = new Dictionary<Transform, Pose>();
		private readonly HashSet<string> animatedPaths = new HashSet<string>();
		private readonly Dictionary<Transform, Sample> samples = new Dictionary<Transform, Sample>();
		private readonly Dictionary<Transform, Pose> applied = new Dictionary<Transform, Pose>();

		[NonSerialized]
		private AnimPoseFile animPoses;
		private int clipIndex = -1;
		private float clipTime = 0.5f;
		private bool playing, loop = true;
		private int speedIndex = 2;
		private double lastTick;
		private bool needsRefresh;
		private string activeLayer;
		private string shareFor; // the caches of DrawShare belong to this file
		private List<string> shareOthers, shareMembers;
		[SerializeField]
		private string undoState; // the layers as Unity's undo sees them
		// how every part looked when it was loaded (kept over script reloads): only what moved since then is the user's change
		[SerializeField]
		private List<string> loadedKeys = new List<string>();
		[SerializeField]
		private List<Vector3> loadedPositions = new List<Vector3>();
		[SerializeField]
		private List<Quaternion> loadedRotations = new List<Quaternion>();
		private readonly Dictionary<string, Pose> copied = new Dictionary<string, Pose>(); // a key's changes by bone
		private bool copiedLocal = true;
		private int gizmo = -1; // 0 left hand, 1 right hand (animated), 2 the handguard grip pose, 3 the magazine
		private int activeWeld = -1; // in file.animWelds
		private int dragWeld = -1; // the weld whose end is held on the timeline
		private bool dragWeldEnd;
		private bool gizmoTurn;
		private bool singleFingers;
		private int fingerAxis = 2;
		private float fingerStep = 5f;
		private int stepIndex;
		private int dragKey = -1; // the key held on the timeline
		private bool followCamera = true;
		private bool showPoints;

		private GameObject hands;
		private bool showHands = true, showBones = true;
		private Camera adsCamera;
		private RenderTexture adsTexture;
		private float adsFov = 25f;

		[MenuItem("Reconstruction/Weapon Tuning")]
		public static void Open()
		{
			GetWindow<WeaponTuningWindow>(false, "Weapon Tuning", true).Show();
		}

		private void OnEnable()
		{
			titleContent = new GUIContent("Weapon Tuning");
			minSize = new Vector2(360, 300);
			RefreshFiles();
			SceneView.onSceneGUIDelegate -= OnScene;
			SceneView.onSceneGUIDelegate += OnScene;
			EditorApplication.update -= Tick;
			EditorApplication.update += Tick;
			Undo.undoRedoPerformed -= OnUndoRedo;
			Undo.undoRedoPerformed += OnUndoRedo;
			FindPreview();
		}

		private void OnDisable()
		{
			SceneView.onSceneGUIDelegate -= OnScene;
			EditorApplication.update -= Tick;
			Undo.undoRedoPerformed -= OnUndoRedo;
			Tools.hidden = false;
			if (adsCamera != null)
			{
				DestroyImmediate(adsCamera.gameObject);
			}
			if (adsTexture != null)
			{
				adsTexture.Release();
				DestroyImmediate(adsTexture);
			}
		}

		private void OnDestroy()
		{
			if (dirty && file != null && EditorUtility.DisplayDialog("Weapon Tuning", "Save the changes to " + Path.GetFileName(filePath) + "?", "Save", "Discard"))
			{
				Save();
			}
		}

		private void RefreshFiles()
		{
			files = WeaponTuning.FindFiles();
			if (filePath != null)
			{
				fileIndex = Math.Max(0, Array.IndexOf(files, filePath));
			}
		}

		private void Say(string text, MessageType type = MessageType.Info)
		{
			status = text;
			statusType = type;
			Repaint();
		}

		/// <summary>Runs after this GUI pass: scene switches, dialogs and progress bars inside OnGUI break its layout.</summary>
		private void Defer(Action action)
		{
			EditorApplication.delayCall += () =>
			{
				action();
				Repaint();
				SceneView.RepaintAll();
			};
			GUIUtility.ExitGUI();
		}

		// ------------------------------------------------------------------------------------------------ preview

		private bool PreviewAlive
		{
			get { return file != null && instances.Count > 0 && instances.All(i => i.Root != null); }
		}

		private void OpenPreview()
		{
			if (dirty && !EditorUtility.DisplayDialog("Weapon Tuning", "Discard the unsaved changes?", "Discard", "Cancel"))
			{
				return;
			}
			if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
			{
				return;
			}
			filePath = files[fileIndex];
			file = WeaponTuning.Load(filePath);
			dirty = false;
			EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
			GameObject root = new GameObject(PreviewRootName);
			GameObject light = new GameObject("Light");
			light.transform.SetParent(root.transform, false);
			Light l = light.AddComponent<Light>();
			l.type = LightType.Directional;
			l.intensity = 1.1f;
			light.transform.rotation = Quaternion.Euler(40f, -30f, 0f);
			RenderSettings.ambientLight = new Color(0.5f, 0.5f, 0.5f);
			instances.Clear();
			loadedKeys.Clear();
			loadedPositions.Clear();
			loadedRotations.Clear();
			StringBuilder problems = new StringBuilder();
			GameObject m = Spawn(file.modelPrefab, root.transform, problems);
			if (m == null)
			{
				Say("Model prefab not found: " + file.modelPrefab, MessageType.Error);
				return;
			}
			foreach (WeaponTuningPart part in file.parts)
			{
				// a part's own slot (the dust cover's mod_sight_rear) before the weapon's bone of the same name
				Transform slot = instances.Skip(1).Select(i => FindDeep(i.Root.transform, part.slot)).LastOrDefault(t => t != null) ?? FindDeep(m.transform, part.slot);
				if (slot == null)
				{
					problems.AppendLine("slot " + part.slot + " is not in the model");
					continue;
				}
				GameObject p = Spawn(part.prefab, slot, problems);
				if (p != null)
				{
					p.transform.localPosition = Vector3.zero;
					p.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
					p.transform.localScale = Vector3.one;
				}
			}
			BindPreview();
			undoState = StateText();
			LoadPoses(false);
			BuildHands();
			SetTask(task);
			RefreshPose();
			if (followCamera)
			{
				FirstPersonView();
			}
			Say(problems.Length > 0 ? problems.ToString().Trim() : "Ready. Pick a task above.", problems.Length > 0 ? MessageType.Warning : MessageType.Info);
		}

		private GameObject Spawn(string prefab, Transform parent, StringBuilder problems)
		{
			GameObject asset = AssetDatabase.LoadAssetAtPath<GameObject>(prefab);
			if (asset == null)
			{
				problems.AppendLine("missing " + prefab);
				return null;
			}
			GameObject go = (GameObject)Instantiate(asset);
			go.name = asset.name;
			go.transform.SetParent(parent, false);
			foreach (Transform t in go.GetComponentsInChildren<Transform>(true))
			{
				t.gameObject.hideFlags = HideFlags.None; // imported prefabs hide their children
			}
			foreach (Animator a in go.GetComponentsInChildren<Animator>(true))
			{
				a.enabled = false;
			}
			Instance inst = new Instance { Prefab = prefab, Root = go };
			instances.Add(inst);
			foreach (Transform t in go.GetComponentsInChildren<Transform>(true))
			{
				SetLoaded(LoadedKey(inst, t), t);
			}
			return go;
		}

		private static string LoadedKey(Instance inst, Transform t)
		{
			return inst.Prefab + "|" + WeaponTuning.PathOf(t, inst.Root.transform);
		}

		private void SetLoaded(string key, Transform t)
		{
			int i = loadedKeys.IndexOf(key);
			if (i < 0)
			{
				loadedKeys.Add(key);
				loadedPositions.Add(t.localPosition);
				loadedRotations.Add(t.localRotation);
				return;
			}
			loadedPositions[i] = t.localPosition;
			loadedRotations[i] = t.localRotation;
		}

		private bool MovedSinceLoaded(string key, Transform t)
		{
			int i = loadedKeys.IndexOf(key);
			return i >= 0 && (!Close(loadedPositions[i], t.localPosition) || !Close(loadedRotations[i], t.localRotation, 1e-5f));
		}

		/// <summary>A preview that stayed open while its prefabs were rebuilt: what the user did not move follows the prefab
		/// (saving the old values as changes put an earlier magazine's rounds back, 1.0.4 to 1.0.6).</summary>
		private void FollowPrefabs()
		{
			foreach (Instance inst in instances)
			{
				GameObject asset = AssetDatabase.LoadAssetAtPath<GameObject>(inst.Prefab);
				if (asset == null)
				{
					continue;
				}
				foreach (Transform t in inst.Root.GetComponentsInChildren<Transform>(true))
				{
					if (t == inst.Root.transform || OwnerOf(t) != inst || (inst == instances[0] && IsAnimated(t)))
					{
						continue;
					}
					string key = LoadedKey(inst, t);
					Transform a = WeaponTuning.Resolve(asset.transform, WeaponTuning.PathOf(t, inst.Root.transform));
					if (a == null || MovedSinceLoaded(key, t))
					{
						continue;
					}
					t.localPosition = a.localPosition;
					t.localRotation = a.localRotation;
					SetLoaded(key, t);
				}
			}
		}

		/// <summary>After a script reload: find the preview scene's objects again.</summary>
		private void FindPreview()
		{
			GameObject root = GameObject.Find(PreviewRootName);
			if (root == null || files.Length == 0)
			{
				return;
			}
			if (file == null)
			{
				filePath = filePath ?? files[fileIndex];
				file = WeaponTuning.Load(filePath);
			}
			instances.Clear();
			Dictionary<string, string> byName = new Dictionary<string, string>();
			foreach (string p in new[] { file.modelPrefab }.Concat(file.parts.Select(x => x.prefab)))
			{
				byName[Path.GetFileNameWithoutExtension(p)] = p;
			}
			foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
			{
				string prefab;
				if (t != root.transform && byName.TryGetValue(t.name, out prefab) && !instances.Any(i => i.Prefab == prefab))
				{
					instances.Add(new Instance { Prefab = prefab, Root = t.gameObject });
				}
			}
			if (instances.Count == 0 || instances[0].Prefab != file.modelPrefab || loadedKeys.Count == 0)
			{
				instances.Clear(); // also a preview from an earlier session: nothing tells its old values from changes
				return;
			}
			BindPreview();
			undoState = StateText();
			LoadPoses(false);
			FollowPrefabs();
			BuildHands();
			RefreshPose();
		}

		private void BindPreview()
		{
			model = instances[0].Root.transform;
			aim = FindDeep(model, "aim_camera");
			weaponFrame = FindDeep(model, "weapon");
			fireport = FindDeep(model, "fireport");
			gameCamera = FindDeep(model, "Camera_animated");
			modelPaths.Clear();
			rest.Clear();
			applied.Clear();
			foreach (Transform t in model.GetComponentsInChildren<Transform>(true))
			{
				if (OwnerOf(t) == instances[0] && t != model)
				{
					modelPaths[WeaponTuning.PathOf(t, model)] = t;
					rest[t] = new Pose(t.localPosition, t.localRotation);
				}
			}
			for (int s = 0; s < 2; s++)
			{
				string x = s == 0 ? "L" : "R";
				Arm a = new Arm
				{
					Upper = OwnedDeep("Base Human" + x + "Upperarm"),
					Fore = OwnedDeep("Base Human" + x + "Forearm1"),
					Palm = OwnedDeep("Base Human" + x + "Palm"),
					Ik = OwnedDeep("weapon_" + x + "_IK_marker"),
					HandMarker = OwnedDeep("weapon_" + x + "_hand_marker")
				};
				if (a.Palm != null)
				{
					a.Hand = a.Palm.GetComponentsInChildren<Transform>(true);
					a.Pose = MakePose(a.Palm);
				}
				arms[s] = a;
			}
			// the handguard's grip poses; the game uses the deepest Common one (Player.method_49)
			grips.Clear();
			activeGrip = null;
			int best = -1;
			foreach (Instance inst in instances.Skip(1))
			{
				foreach (GripPose g in inst.Root.GetComponentsInChildren<GripPose>(true))
				{
					HandPose p = MakePose(g.transform);
					p.Common = g.GripType == GripPose.EGripType.Common;
					grips.Add(p);
					int depth = Depth(g.transform, model);
					if (p.Common && depth > best)
					{
						best = depth;
						activeGrip = p;
					}
				}
			}
		}

		private Transform OwnedDeep(string name)
		{
			foreach (Transform t in model.GetComponentsInChildren<Transform>(true))
			{
				if (t.name == name && OwnerOf(t) == instances[0])
				{
					return t;
				}
			}
			return null;
		}

		private static int Depth(Transform t, Transform root)
		{
			int d = 0;
			while (t != null && t != root)
			{
				t = t.parent;
				d++;
			}
			return d;
		}

		private static HandPose MakePose(Transform palm)
		{
			HandPose pose = new HandPose { Palm = palm };
			for (int i = 0; i < palm.childCount; i++)
			{
				Transform b = palm.GetChild(i);
				int digit = DigitOf(b.name);
				if (digit < 1 || digit > 5)
				{
					continue;
				}
				Finger f = new Finger();
				Transform c = b;
				while (c != null)
				{
					f.Chain.Add(c);
					Transform next = null;
					for (int k = 0; k < c.childCount; k++)
					{
						if (c.GetChild(k).name.Contains("Digit"))
						{
							next = c.GetChild(k);
							break;
						}
					}
					c = next;
				}
				pose.Fingers[digit - 1] = f;
			}
			return pose;
		}

		/// <summary>"Base HumanLDigit23 1" -> 2 (finger number, 1 = thumb).</summary>
		private static int DigitOf(string name)
		{
			int k = name.IndexOf("Digit", StringComparison.Ordinal);
			if (k < 0 || k + 5 >= name.Length || !char.IsDigit(name[k + 5]))
			{
				return -1;
			}
			return name[k + 5] - '0';
		}

		private static Transform FindDeep(Transform root, string name)
		{
			foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
			{
				if (t.name == name)
				{
					return t;
				}
			}
			return null;
		}

		private Instance OwnerOf(Transform t)
		{
			Instance best = null;
			foreach (Instance i in instances)
			{
				if (i.Root != null && t.IsChildOf(i.Root.transform) && (best == null || i.Root.transform.IsChildOf(best.Root.transform)))
				{
					best = i;
				}
			}
			return best;
		}

		/// <summary>Scene view from the game's first-person camera point (Camera_animated, which the clips move).</summary>
		private void FirstPersonView()
		{
			SceneView sv = SceneView.lastActiveSceneView;
			if (sv == null || gameCamera == null)
			{
				return;
			}
			Quaternion rot = Quaternion.LookRotation(-gameCamera.up, gameCamera.forward);
			const float size = 0.05f; // the scene camera sits about this far behind its pivot
			sv.LookAtDirect(gameCamera.position + rot * Vector3.forward * size, rot, size);
			sv.Repaint();
		}

		private void FrameWeapon()
		{
			SceneView sv = SceneView.lastActiveSceneView;
			if (sv != null && weaponFrame != null)
			{
				sv.LookAt(weaponFrame.TransformPoint(new Vector3(0f, -0.4f, -0.05f)), Quaternion.LookRotation(Vector3.right + Vector3.forward * 0.3f), 0.55f);
			}
		}

		// ------------------------------------------------------------------------------------------------ hands

		private string HandsFolder
		{
			get
			{
				string skin = string.IsNullOrEmpty(file.handsSkin) ? "hands" : Path.GetFileNameWithoutExtension(file.handsSkin);
				return Path.Combine(Path.Combine(WeaponTuning.SdkRoot, "PortWork/_hands"), skin);
			}
		}

		private void BuildHands()
		{
			if (hands != null)
			{
				DestroyImmediate(hands);
			}
			if (!PreviewAlive)
			{
				return;
			}
			Transform root = model.parent;
			Transform old = root.Find(WeaponTuningHands.ObjectName);
			if (old != null)
			{
				DestroyImmediate(old.gameObject);
			}
			if (!showHands)
			{
				return;
			}
			string folder = HandsFolder;
			if (!File.Exists(Path.Combine(folder, "hands.json")))
			{
				string bundle = Path.Combine(file.alphaStreamingAssets ?? "", file.handsSkin ?? "");
				if (!File.Exists(bundle))
				{
					Say("The hands could not be found (Settings > Hands): " + bundle, MessageType.Warning);
					return;
				}
				try
				{
					EditorUtility.DisplayProgressBar("Weapon Tuning", "copying the hands out of the game (python)", 0.5f);
					string err;
					int code = Run(file.python, "-I \"" + Path.Combine(WeaponTuning.Abs(file.tools), "hands_export.py") + "\" \"" + bundle + "\" \"" + folder + "\"", out err);
					if (code != 0)
					{
						Say("Copying the hands failed:\n" + err, MessageType.Error);
						return;
					}
				}
				finally
				{
					EditorUtility.ClearProgressBar();
				}
			}
			string error;
			hands = WeaponTuningHands.Build(folder, model, root, out error);
			if (hands == null)
			{
				Say("Hands: " + error, MessageType.Warning);
			}
		}

		// ------------------------------------------------------------------------------------------------ clips

		private string PosesPath
		{
			get { return file == null || string.IsNullOrEmpty(file.animPlan) ? "" : Path.Combine(Path.GetDirectoryName(WeaponTuning.Abs(file.animPlan)), "anim_poses.json"); }
		}

		private AnimPoseClip Clip
		{
			get { return animPoses != null && clipIndex >= 0 && clipIndex < animPoses.clips.Count ? animPoses.clips[clipIndex] : null; }
		}

		private int FrameCount
		{
			get { return Clip == null ? 1 : Mathf.Max(2, Clip.samples); }
		}

		private int Frame
		{
			get { return Mathf.RoundToInt(clipTime * (FrameCount - 1)); }
		}

		private void SetFrame(int f)
		{
			playing = false;
			clipTime = Mathf.Clamp01(f / (float)(FrameCount - 1));
			int k = task == Task.Reloads ? KeyAt(ActiveLayer, clipTime) : -1;
			if (k >= 0)
			{
				clipTime = ActiveLayer.keys[k]; // keys of a layer shared with longer or shorter clips fall between frames
			}
			needsRefresh = true;
		}

		private void LoadPoses(bool resample)
		{
			if (string.IsNullOrEmpty(file.animPlan))
			{
				Say("The tuning file has no animPlan (the weapon's plan.json): animations are not available.", MessageType.Warning);
				return;
			}
			string path = PosesPath;
			try
			{
				if (resample || !File.Exists(path))
				{
					EditorUtility.DisplayProgressBar("Weapon Tuning", "reading the weapon's animations (python, about 20 s, only once)", 0.3f);
					string tools = WeaponTuning.Abs(file.tools);
					string err;
					int code = Run(file.python, "-I \"" + Path.Combine(tools, "with_alpha_deps.py") + "\" \"" + file.alphaStreamingAssets + "\" \"" +
						Path.Combine(tools, "anim_tune.py") + "\" sample \"" + WeaponTuning.Abs(file.animPlan) + "\" \"" + path + "\" . 30", out err);
					if (code != 0)
					{
						Say("Reading the animations failed:\n" + err, MessageType.Error);
						return;
					}
				}
				EditorUtility.DisplayProgressBar("Weapon Tuning", "loading the animations", 0.8f);
				animPoses = JsonUtility.FromJson<AnimPoseFile>(File.ReadAllText(path));
				animatedPaths.Clear();
				foreach (AnimPoseClip c in animPoses.clips)
				{
					foreach (AnimPoseBone b in c.bones)
					{
						animatedPaths.Add(b.path);
					}
				}
				if (Clip == null)
				{
					clipIndex = PickClip("idle_armed");
					clipTime = 0.5f;
				}
				needsRefresh = true;
			}
			finally
			{
				EditorUtility.ClearProgressBar();
			}
		}

		/// <summary>The clip named like this with the most bones (some names exist twice: a full and a hands-only one).</summary>
		private int PickClip(string contains)
		{
			if (animPoses == null)
			{
				return -1;
			}
			int best = -1;
			for (int i = 0; i < animPoses.clips.Count; i++)
			{
				AnimPoseClip c = animPoses.clips[i];
				if (c.name.Contains(contains) && (best < 0 || c.bones.Count > animPoses.clips[best].bones.Count))
				{
					best = i;
				}
			}
			return best >= 0 ? best : (animPoses.clips.Count > 0 ? 0 : -1);
		}

		private static string FriendlyName(string clip)
		{
			foreach (string[] f in Friendly)
			{
				if (clip.EndsWith(f[0]))
				{
					return f[1];
				}
			}
			return null;
		}

		private bool IsEditable(Transform t)
		{
			if (t == null)
			{
				return false;
			}
			string n = t.name;
			return n == "weapon_L_IK_marker" || n == "weapon_R_IK_marker" || n == Magazine || n.Contains("HumanLDigit") || n.Contains("HumanRDigit");
		}

		/// <summary>Transforms of the model the clips set every frame (their prefab values do not matter).</summary>
		/// <summary>Points the clips hold still: anim_tune.py writes the model's own position into them (a longer or shorter barrel).</summary>
		private static bool IsFixedPoint(Transform t)
		{
			return t.name == "mod_muzzle" || t.name == "fireport";
		}

		private bool IsAnimated(Transform t)
		{
			if (t == aim || IsFixedPoint(t))
			{
				return false;
			}
			string n = t.name;
			if (n.StartsWith("Base Human") || n.StartsWith("mod_magazine") || n.StartsWith("Bend_Goal") || n.EndsWith("_marker"))
			{
				return true;
			}
			return model != null && animatedPaths.Contains(WeaponTuning.PathOf(t, model));
		}

		private WeaponAnimLayer LayerNamed(string name)
		{
			return file == null || name == null ? null : file.animLayers.FirstOrDefault(l => l.name == name);
		}

		/// <summary>The layers that change (clip, bone), in the order they are applied (the file's, like anim_tune.py).</summary>
		private List<WeaponAnimOffset> StackFor(string clip, string bone)
		{
			return file.animOffsets.Where(o =>
			{
				if (o.bone != bone)
				{
					return false;
				}
				WeaponAnimLayer l = LayerNamed(o.group);
				return l != null && l.enabled && WeaponAnim.Matches(l.clips, clip);
			}).ToList();
		}

		/// <summary>p with the changes of stack on top at normalised clip time t.</summary>
		private Pose Apply(Pose p, Sample s, IEnumerable<WeaponAnimOffset> stack, AnimPoseClip clip, float t)
		{
			foreach (WeaponAnimOffset o in stack)
			{
				WeaponAnimLayer l = LayerNamed(o.group);
				float w = LayerWeight(l, clip, t);
				if (w <= 0f)
				{
					continue;
				}
				Vector3 dp;
				Quaternion dr;
				WeaponAnim.Value(o, l, t, out dp, out dr);
				if (s.HasP)
				{
					p.P += (l.local ? p.R * dp : dp) * w;
				}
				if (s.HasR)
				{
					p.R = p.R * WeaponAnim.Pow(dr, w);
				}
			}
			return p;
		}

		private Pose WithOffsets(Sample s, AnimPoseClip clip, string bone, float t)
		{
			return Apply(s.Raw, s, StackFor(clip.name, bone), clip, t);
		}

		/// <summary>Poses everything for the shown frame: clip, edits, arms on their targets, twist, fingers.</summary>
		private void RefreshPose()
		{
			needsRefresh = false;
			if (!PreviewAlive)
			{
				return;
			}
			foreach (KeyValuePair<Transform, Pose> r in rest)
			{
				if (r.Key != null && IsAnimated(r.Key))
				{
					r.Key.localPosition = r.Value.P;
					r.Key.localRotation = r.Value.R;
				}
			}
			samples.Clear();
			applied.Clear();
			ClearGripChanged();
			AnimPoseClip clip = Clip;
			if (hands != null)
			{
				hands.SetActive(clip != null);
			}
			if (clip == null)
			{
				SceneView.RepaintAll();
				return;
			}
			int n = Mathf.Max(2, clip.samples);
			float f = Mathf.Clamp01(clipTime) * (n - 1);
			int a = Mathf.Clamp((int)f, 0, n - 1), b = Mathf.Min(a + 1, n - 1);
			float w = f - a;
			foreach (AnimPoseBone bone in clip.bones)
			{
				Transform t;
				if (!modelPaths.TryGetValue(bone.path, out t) || t == aim || IsFixedPoint(t))
				{
					continue; // aim_camera: the Sights task's value counts, anim_tune.py writes it into the clips
				}
				Sample s = new Sample { Raw = new Pose(t.localPosition, t.localRotation) };
				if (bone.position != null && bone.position.Length >= 3 * n)
				{
					s.HasP = true;
					s.Raw.P = Vector3.Lerp(V3(bone.position, a), V3(bone.position, b), w);
				}
				if (bone.rotation != null && bone.rotation.Length >= 4 * n)
				{
					s.HasR = true;
					s.Raw.R = Quaternion.Slerp(Q(bone.rotation, a), Q(bone.rotation, b), w);
				}
				samples[t] = s;
				Pose p = WithOffsets(s, clip, t.name, clipTime);
				t.localPosition = p.P;
				t.localRotation = p.R;
			}
			ShowWelds(clip);
			for (int side = 0; side < 2; side++)
			{
				Arm arm = arms[side];
				if (arm == null || arm.Ik == null || arm.Palm == null)
				{
					continue;
				}
				Vector3 tp = arm.Ik.position;
				Quaternion tr = arm.Ik.rotation;
				arm.GripWeight = 0f;
				if (side == 0 && activeGrip != null && arm.HandMarker != null)
				{
					arm.GripWeight = Mathf.InverseLerp(GripRange, 0f, Vector3.Distance(arm.Ik.position, arm.HandMarker.position));
					tp = Vector3.Lerp(tp, activeGrip.Palm.position, arm.GripWeight);
					tr = Quaternion.Lerp(tr, activeGrip.Palm.rotation, arm.GripWeight);
				}
				List<WeaponTuningHands.Twist> twist = WeaponTuningHands.CaptureTwist(arm.Fore, arm.Palm);
				WeaponTuningHands.SolveArm(arm.Upper, arm.Fore, arm.Palm, tp, tr);
				WeaponTuningHands.RelaxTwist(twist, arm.Fore, arm.Palm);
				if (side == 0 && arm.GripWeight > 0f && activeGrip != null)
				{
					// HandPoser.method_9: the fingers take the grip pose's (matched by order)
					Transform[] g = activeGrip.Palm.GetComponentsInChildren<Transform>(true);
					for (int i = 1; i < arm.Hand.Length && i < g.Length; i++)
					{
						arm.Hand[i].localRotation = Quaternion.Lerp(arm.Hand[i].localRotation, g[i].localRotation, arm.GripWeight);
					}
				}
				arm.PalmShown = new Pose(arm.Palm.position, arm.Palm.rotation);
			}
			if (followCamera)
			{
				FirstPersonView();
			}
			foreach (Transform t in samples.Keys)
			{
				if (IsEditable(t))
				{
					applied[t] = new Pose(t.localPosition, t.localRotation);
				}
			}
			ClearGripChanged();
			SceneView.RepaintAll();
		}

		/// <summary>hasChanged of the grip pose's bones marks a change made with Unity's own tools.</summary>
		private void ClearGripChanged()
		{
			if (activeGrip != null && activeGrip.Palm != null)
			{
				foreach (Transform t in activeGrip.Palm.GetComponentsInChildren<Transform>(true))
				{
					t.hasChanged = false;
				}
			}
		}

		private static Vector3 V3(float[] a, int i)
		{
			return new Vector3(a[i * 3], a[i * 3 + 1], a[i * 3 + 2]);
		}

		private static Quaternion Q(float[] a, int i)
		{
			return new Quaternion(a[i * 4], a[i * 4 + 1], a[i * 4 + 2], a[i * 4 + 3]);
		}

		/// <summary>Component compare: Quaternion.Angle has about 0.03 degrees of float noise near 0.</summary>
		private static bool Close(Quaternion a, Quaternion b, float eps = 2e-6f)
		{
			float d = Mathf.Abs(a.x - b.x) + Mathf.Abs(a.y - b.y) + Mathf.Abs(a.z - b.z) + Mathf.Abs(a.w - b.w);
			float n = Mathf.Abs(a.x + b.x) + Mathf.Abs(a.y + b.y) + Mathf.Abs(a.z + b.z) + Mathf.Abs(a.w + b.w);
			return Mathf.Min(d, n) < eps; // q and -q are the same rotation
		}

		private static bool Close(Vector3 a, Vector3 b)
		{
			return (a - b).sqrMagnitude < 1e-12f;
		}

		// ------------------------------------------------------------------------------------------------ editing

		/// <summary>A hand target or finger joint was moved (handle, Unity's tools, Undo): store it in the edit of the
		/// current task. A palm bone dragged directly becomes a move of its hand.</summary>
		private void DetectEdits()
		{
			AnimPoseClip clip = Clip;
			if (clip == null)
			{
				return;
			}
			for (int side = 0; side < 2; side++)
			{
				Arm arm = arms[side];
				if (arm != null && arm.Palm != null && (!Close(arm.Palm.position, arm.PalmShown.P) || !Close(arm.Palm.rotation, arm.PalmShown.R, 1e-5f)))
				{
					Vector3 p = arm.Palm.position;
					Quaternion r = arm.Palm.rotation;
					arm.Palm.position = arm.PalmShown.P;
					arm.Palm.rotation = arm.PalmShown.R;
					MoveHand(side, p, r);
					return;
				}
			}
			foreach (KeyValuePair<Transform, Pose> kv in applied.ToArray())
			{
				Transform t = kv.Key;
				if (t == null || (Close(t.localPosition, kv.Value.P) && Close(t.localRotation, kv.Value.R)))
				{
					continue;
				}
				string why = StoreEdit(t, clip);
				if (why != null)
				{
					t.localPosition = kv.Value.P;
					t.localRotation = kv.Value.R;
					Say(why, MessageType.Warning);
				}
				needsRefresh = true;
			}
		}

		/// <summary>The layer a change of a hand goes into: the right hand's permanent one, or the active reload layer
		/// (a new one for the shown animation when none is picked).</summary>
		private WeaponAnimLayer EditFor(Transform t, AnimPoseClip clip, out string why)
		{
			why = null;
			if (t.name == Magazine && task != Task.Reloads)
			{
				why = "Pick Animations to move the magazine.";
				return null;
			}
			bool right = t.name.Contains("_R_") || t.name.Contains("HumanR");
			if (task == Task.RightHand)
			{
				if (!right)
				{
					why = "Pick Left hand above to change the left hand.";
					return null;
				}
				WeaponAnimLayer l = LayerNamed(WeaponTuning.RightLayer);
				if (l == null)
				{
					l = new WeaponAnimLayer { name = WeaponTuning.RightLayer, clips = "" };
					SetGripBone(l, true);
					file.animLayers.Insert(0, l);
				}
				l.enabled = true;
				if (LayerWeight(l, clip, clipTime) < 0.99f)
				{
					why = "Here the right hand is off its grip. Press Idle under \"Check it in\" to change how it holds it, or use Animations for this moment.";
					return null;
				}
				return l;
			}
			if (task == Task.Reloads)
			{
				WeaponAnimLayer l = ActiveLayer ?? NewLayer();
				if (!l.enabled)
				{
					why = "The layer \"" + l.name + "\" is turned off: tick it to change it.";
					return null;
				}
				return l;
			}
			why = task == Task.LeftHand ? "Pick Right hand above to change the right hand." : "Pick Idle grip or Animations to change the hands.";
			return null;
		}

		/// <summary>Stores the bone's shown pose: in a keyed layer on the key at this frame (made when there is none),
		/// so that all the layers together give exactly what is shown.</summary>
		private string StoreEdit(Transform t, AnimPoseClip clip)
		{
			Sample s;
			if (!samples.TryGetValue(t, out s))
			{
				return "This animation does not move " + t.name + ".";
			}
			Pose want = new Pose(t.localPosition, t.localRotation);
			if (t.name.Contains("HumanLDigit") && arms[0] != null && arms[0].GripWeight > 0.001f && activeGrip != null)
			{
				if (arms[0].GripWeight > 0.9f)
				{
					return "Here the left hand is on the handguard: its fingers are set in Idle grip.";
				}
				want.R = Unblend(want.R, GripTwin(t).localRotation, arms[0].GripWeight);
			}
			string why;
			if (StoreInWeld(t.name, clip, ref want, out why))
			{
				return why;
			}
			WeaponAnimLayer layer = EditFor(t, clip, out why);
			if (layer == null)
			{
				return why;
			}
			Change("Change hand", () =>
			{
				int key = layer.name == WeaponTuning.RightLayer ? -1 : EnsureKey(layer);
				SolveChange(OffsetOf(layer, t.name), layer, key, s, clip, clipTime, want, true);
			});
			return null;
		}

		/// <summary>The layer's change of a bone; a new one changes nothing yet.</summary>
		private WeaponAnimOffset OffsetOf(WeaponAnimLayer layer, string bone)
		{
			WeaponAnimOffset e = file.animOffsets.FirstOrDefault(o => o.group == layer.name && o.bone == bone);
			if (e == null)
			{
				e = new WeaponAnimOffset
				{
					group = layer.name,
					bone = bone,
					keyPositions = layer.keys.Select(k => Vector3.zero).ToList(),
					keyRotations = layer.keys.Select(k => Quaternion.identity).ToList()
				};
				file.animOffsets.Add(e);
			}
			return e;
		}

		/// <summary>Sets e (on key, or its constant when key &lt; 0) so the bone comes out at want at clip time t: with
		/// every layer (withLater), or with those up to e's own. e has to count fully there.</summary>
		private void SolveChange(WeaponAnimOffset e, WeaponAnimLayer layer, int key, Sample s, AnimPoseClip clip, float t, Pose want, bool withLater)
		{
			List<WeaponAnimOffset> stack = StackFor(clip.name, e.bone);
			int at = stack.IndexOf(e);
			Pose before = Apply(s.Raw, s, stack.Take(at), clip, t);
			// what the layers after this one add, taken off again
			List<WeaponAnimOffset> later = withLater ? stack.Skip(at + 1).ToList() : new List<WeaponAnimOffset>();
			Quaternion turn = Apply(new Pose(Vector3.zero, Quaternion.identity), s, later, clip, t).R;
			Quaternion r = want.R * Quaternion.Inverse(turn);
			Vector3 p = want.P - Apply(new Pose(Vector3.zero, r), s, later, clip, t).P;
			Vector3 dp = s.HasP ? p - before.P : Vector3.zero;
			if (layer.local)
			{
				dp = Quaternion.Inverse(before.R) * dp;
			}
			Quaternion dr = s.HasR ? Quaternion.Inverse(before.R) * r : Quaternion.identity;
			if (dp.magnitude < 2e-6f)
			{
				dp = Vector3.zero;
			}
			if (key >= 0)
			{
				e.keyPositions[key] = dp;
				e.keyRotations[key] = dr;
			}
			else
			{
				e.position = dp;
				e.rotation = dr;
			}
		}

		// ---- welds: a hand held by the magazine, or the magazine by a hand

		private static string HandBone(int side)
		{
			return side == 0 ? "weapon_L_IK_marker" : "weapon_R_IK_marker";
		}

		private static int SideOf(WeaponAnimWeld w)
		{
			return (w.bone == Magazine ? w.to : w.bone) == HandBone(1) ? 1 : 0;
		}

		private static string WeldName(WeaponAnimWeld w)
		{
			string hand = SideOf(w) == 1 ? "right hand" : "left hand";
			return w.bone == Magazine ? "Magazine follows the " + hand : "The " + hand + " holds on to the magazine";
		}

		private static bool WeldOnClip(WeaponAnimWeld w, AnimPoseClip clip)
		{
			return clip != null && WeaponAnim.Matches(w.clips, clip.name);
		}

		/// <summary>The bone's pose at t with every layer, before the welds.</summary>
		private Pose Layered(AnimPoseClip clip, string bone, float t)
		{
			Sample s = SampleAt(clip, bone, t);
			return s == null ? new Pose(Vector3.zero, Quaternion.identity) : WithOffsets(s, clip, bone, t);
		}

		/// <summary>Do both bones of the weld move in this clip, under the same parent? (anim_tune.py weld_bones)</summary>
		private bool CanWeld(AnimPoseClip clip, string bone, string to)
		{
			Sample a = SampleAt(clip, bone, 0f), b = SampleAt(clip, to, 0f);
			return a != null && b != null && a.HasP && a.HasR && b.HasP && b.HasR && Parent(clip, bone) == Parent(clip, to);
		}

		private static string Parent(AnimPoseClip clip, string bone)
		{
			string path = clip.bones.First(x => x.path == bone || x.path.EndsWith("/" + bone)).path;
			return path.Substring(0, Mathf.Max(0, path.LastIndexOf('/')));
		}

		private List<WeaponAnimWeld> WeldsOf(AnimPoseClip clip)
		{
			return file.animWelds.Where(w => w.enabled && WeldOnClip(w, clip) && CanWeld(clip, w.bone, w.to)).ToList();
		}

		/// <summary>The bone's pose at t with the welds on it. What it is welded to may be welded itself; a loop falls back
		/// on the pose without welds (anim_tune.py welded).</summary>
		private Pose Welded(AnimPoseClip clip, List<WeaponAnimWeld> welds, string bone, float t, params string[] busy)
		{
			Pose p = Layered(clip, bone, t);
			foreach (WeaponAnimWeld w in welds)
			{
				float k = w.bone == bone && !busy.Contains(w.to) ? WeaponAnim.Weight(w, t) : 0f;
				if (k > 0f)
				{
					Pose held = HeldPose(w, Welded(clip, welds, w.to, t, busy.Concat(new[] { bone }).ToArray()));
					p = new Pose(Vector3.Lerp(p.P, held.P, k), WeaponAnim.Blend(p.R, held.R, k));
				}
			}
			return p;
		}

		private static Pose HeldPose(WeaponAnimWeld w, Pose to)
		{
			return new Pose(to.P + to.R * w.position, to.R * w.rotation);
		}

		private static void SetHeld(WeaponAnimWeld w, Pose to, Pose shown)
		{
			w.position = Quaternion.Inverse(to.R) * (shown.P - to.P);
			w.rotation = Quaternion.Inverse(to.R) * shown.R;
		}

		private void ShowWelds(AnimPoseClip clip)
		{
			List<WeaponAnimWeld> welds = WeldsOf(clip);
			if (welds.Count == 0)
			{
				return;
			}
			Dictionary<string, Transform> bones = new Dictionary<string, Transform>();
			foreach (Transform t in samples.Keys.Where(IsEditable))
			{
				bones[t.name] = t;
			}
			foreach (string bone in welds.Select(w => w.bone).Distinct())
			{
				Pose p = Welded(clip, welds, bone, clipTime);
				bones[bone].localPosition = p.P;
				bones[bone].localRotation = p.R;
			}
			foreach (WeaponAnimWeld w in welds)
			{
				float k = WeaponAnim.Weight(w, clipTime);
				for (int i = 0; k > 0f && i < w.fingers.Count; i++)
				{
					Transform f;
					if (bones.TryGetValue(w.fingers[i], out f) && samples[f].HasR)
					{
						f.localRotation = WeaponAnim.Blend(f.localRotation, w.fingerRotations[i], k);
					}
				}
			}
		}

		/// <summary>A welded bone was moved: while the weld counts for more than half, that changes how it holds (for the
		/// whole weld); true then. Otherwise want becomes the pose the layers have to give for it to show like that.</summary>
		private bool StoreInWeld(string bone, AnimPoseClip clip, ref Pose want, out string why)
		{
			why = null;
			List<WeaponAnimWeld> welds = WeldsOf(clip);
			List<WeaponAnimWeld> on = welds.Where(w => (w.bone == bone || w.fingers.Contains(bone)) && WeaponAnim.Weight(w, clipTime) > 0f).ToList();
			if (on.Count > 0 && task != Task.Reloads)
			{
				why = "Here the hand is welded to the magazine: change it in Animations.";
				return true;
			}
			for (int i = on.Count - 1; i >= 0; i--)
			{
				WeaponAnimWeld w = on[i];
				float k = WeaponAnim.Weight(w, clipTime);
				int finger = w.bone == bone ? -1 : w.fingers.IndexOf(bone);
				Pose to = finger < 0 ? Welded(clip, welds, w.to, clipTime, bone) : new Pose();
				Pose held = finger < 0 ? HeldPose(w, to) : new Pose(want.P, w.fingerRotations[finger]);
				if (k < 0.5f)
				{
					want = new Pose((want.P - held.P * k) / (1f - k), WeaponAnim.Blend(held.R, want.R, 1f / (1f - k)));
					continue;
				}
				// the pose under this weld: the layers and the welds before it
				Pose under = Welded(clip, welds.Where(x => !on.Skip(i).Contains(x)).ToList(), bone, clipTime);
				for (int j = 0; finger >= 0 && j < i; j++)
				{
					under.R = WeaponAnim.Blend(under.R, on[j].fingerRotations[on[j].fingers.IndexOf(bone)], WeaponAnim.Weight(on[j], clipTime));
				}
				Pose hold = new Pose(under.P + (want.P - under.P) / k, WeaponAnim.Blend(under.R, want.R, 1f / k));
				Change(finger < 0 ? "Change weld" : "Change welded fingers", () =>
				{
					if (finger < 0)
					{
						SetHeld(w, to, hold);
					}
					else
					{
						w.fingerRotations[finger] = hold.R;
					}
				});
				activeWeld = file.animWelds.IndexOf(w);
				return true;
			}
			return false;
		}

		/// <summary>Welds the hand to the magazine (or the magazine to the hand) as they are at this frame, over the stretch
		/// around it where the hand keeps roughly that hold already.</summary>
		private void NewWeld(int side, bool magazineFollows)
		{
			playing = false;
			AnimPoseClip clip = Clip;
			string bone = magazineFollows ? Magazine : HandBone(side), to = magazineFollows ? HandBone(side) : Magazine;
			string hand = side == 0 ? "left hand" : "right hand";
			if (!CanWeld(clip, bone, to))
			{
				Say("This animation does not move both the " + hand + " and the magazine.", MessageType.Warning);
				return;
			}
			if (side == 0 && arms[0].GripWeight > 0.5f)
			{
				Say("Here the left hand is on the handguard. Go to a frame where it is at the magazine, or move it there first.", MessageType.Warning);
				return;
			}
			List<WeaponAnimWeld> welds = WeldsOf(clip);
			Func<float, WeaponAnimWeld> taken = t => welds.FirstOrDefault(w => (w.bone == bone || (w.bone == to && w.to == bone)) && WeaponAnim.Weight(w, t) > 0f);
			WeaponAnimWeld there = taken(clipTime);
			if (there != null)
			{
				activeWeld = file.animWelds.IndexOf(there);
				Say("There is a weld at this frame already: \"" + WeldName(there) + "\". Shorten it or delete it first.", MessageType.Warning);
				return;
			}
			int last = FrameCount - 1, now = Frame;
			Func<int, Pose> hold = f =>
			{
				WeaponAnimWeld x = new WeaponAnimWeld();
				float t = f == now ? clipTime : f / (float)last;
				SetHeld(x, Welded(clip, welds, to, t), Welded(clip, welds, bone, t));
				return new Pose(x.position, x.rotation);
			};
			Pose here = hold(now);
			Func<int, int, int> reach = (direction, atLeast) =>
			{
				int f = now;
				while (f + direction >= 0 && f + direction <= last && taken((f + direction) / (float)last) == null)
				{
					Pose p = hold(f + direction);
					if (Mathf.Abs(f + direction - now) > atLeast && ((p.P - here.P).magnitude > 0.04f || Quaternion.Angle(p.R, here.R) > 35f))
					{
						break;
					}
					f += direction;
				}
				return f;
			};
			int from = reach(-1, 0), until = reach(1, 5);
			WeaponAnimWeld weld = new WeaponAnimWeld { bone = bone, to = to, clips = Exact(clip.name), position = here.P, rotation = here.R, start = from / (float)last, end = until / (float)last };
			weld.fadeIn = weld.fadeOut = 4f / last;
			Change(magazineFollows ? "Weld magazine to hand" : "Weld hand to magazine", () =>
			{
				file.animWelds.Add(weld);
				if (!magazineFollows)
				{
					HoldFingers(weld, true);
				}
			});
			activeWeld = file.animWelds.Count - 1;
			Say(WeldName(weld) + " from frame " + from + " to " + until + ", the way it is at frame " + now + ". Drag the ends of its green bar if it should start or stop elsewhere.");
		}

		/// <summary>The hand's fingers stay as they are shown now for the whole weld, or move with the animation again.</summary>
		private void HoldFingers(WeaponAnimWeld w, bool on)
		{
			w.fingers.Clear();
			w.fingerRotations.Clear();
			if (!on)
			{
				return;
			}
			foreach (Transform t in samples.Keys.Where(t => samples[t].HasR && t.name.Contains(SideOf(w) == 0 ? "HumanLDigit" : "HumanRDigit")))
			{
				w.fingers.Add(t.name);
				w.fingerRotations.Add(SideOf(w) == 0 && arms[0].GripWeight > 0.001f && activeGrip != null ? Unblend(t.localRotation, GripTwin(t).localRotation, arms[0].GripWeight) : t.localRotation);
			}
		}

		private WeaponAnimWeld ActiveWeld
		{
			get
			{
				WeaponAnimWeld w = activeWeld >= 0 && activeWeld < file.animWelds.Count ? file.animWelds[activeWeld] : null;
				return w != null && WeldOnClip(w, Clip) ? w : null;
			}
		}

		private void SetWeldRange(WeaponAnimWeld w, int from, int until)
		{
			int last = FrameCount - 1;
			from = Mathf.Clamp(from, 0, last);
			until = Mathf.Clamp(until, from, last);
			float s = from / (float)last, e = until / (float)last;
			if (Mathf.Abs(s - w.start) > 1e-6f || Mathf.Abs(e - w.end) > 1e-6f)
			{
				Change("Weld range", () =>
				{
					w.start = s;
					w.end = e;
				});
			}
		}

		// ---- idle grip

		/// <summary>A bone's own pose in a clip at normalised time t, without any change.</summary>
		private Sample SampleAt(AnimPoseClip clip, string bone, float t)
		{
			AnimPoseBone b = clip.bones.FirstOrDefault(x => x.path == bone || x.path.EndsWith("/" + bone));
			Transform tr;
			if (b == null || !modelPaths.TryGetValue(b.path, out tr))
			{
				return null;
			}
			int n = Mathf.Max(2, clip.samples);
			float f = Mathf.Clamp01(t) * (n - 1);
			int i = Mathf.Clamp((int)f, 0, n - 1), j = Mathf.Min(i + 1, n - 1);
			Sample s = new Sample { Raw = rest[tr] };
			if (b.position != null && b.position.Length >= 3 * n)
			{
				s.HasP = true;
				s.Raw.P = Vector3.Lerp(V3(b.position, i), V3(b.position, j), f - i);
			}
			if (b.rotation != null && b.rotation.Length >= 4 * n)
			{
				s.HasR = true;
				s.Raw.R = Quaternion.Slerp(Q(b.rotation, i), Q(b.rotation, j), f - i);
			}
			return s;
		}

		/// <summary>How much of a layer counts at t: its keys' range with the blends, or for an idle-grip layer how far
		/// that hand is at its idle spot in the animation itself.</summary>
		private float LayerWeight(WeaponAnimLayer l, AnimPoseClip clip, float t)
		{
			if (string.IsNullOrEmpty(l.gripBone))
			{
				return WeaponAnim.Weight(l, t);
			}
			Sample s = SampleAt(clip, l.gripBone, t);
			return s == null || !s.HasP || !s.HasR ? 0f : WeaponAnim.OnGrip(s.Raw.P, s.Raw.R, l.gripPosition, l.gripRotation);
		}

		private bool OnlyOnGrip(WeaponAnimLayer l)
		{
			return l == null || !string.IsNullOrEmpty(l.gripBone);
		}

		private void SetGripBone(WeaponAnimLayer l, bool on)
		{
			l.gripBone = "";
			Sample idle = on ? SampleAt(animPoses.clips[PickClip("idle_armed")], "weapon_R_IK_marker", 0f) : null;
			if (idle != null)
			{
				l.gripBone = "weapon_R_IK_marker";
				l.gripPosition = idle.Raw.P;
				l.gripRotation = idle.Raw.R;
			}
		}

		/// <summary>Switches the right hand's change between "only while the hand is on the grip" and the whole of every
		/// animation. The keys of layers made for one animation take over what they lose or gain, so every pose that
		/// was already corrected stays exactly as it was. Returns how many layers that touched.</summary>
		private int SetRightMode(bool onlyOnGrip)
		{
			WeaponAnimLayer right = LayerNamed(WeaponTuning.RightLayer);
			if (right == null)
			{
				return 0;
			}
			string[] bones = file.animOffsets.Where(o => o.group == right.name).Select(o => o.bone).ToArray();
			List<KeyValuePair<WeaponAnimLayer, AnimPoseClip>> own = new List<KeyValuePair<WeaponAnimLayer, AnimPoseClip>>();
			foreach (WeaponAnimLayer l in file.animLayers.Where(x => x != right && x.enabled && x.keys.Count > 0))
			{
				AnimPoseClip clip = animPoses.clips.Where(c => l.clips == Exact(c.name)).OrderByDescending(c => c.bones.Count).FirstOrDefault();
				if (clip != null && file.animOffsets.Any(o => o.group == l.name && bones.Contains(o.bone)))
				{
					own.Add(new KeyValuePair<WeaponAnimLayer, AnimPoseClip>(l, clip));
				}
			}
			int touched = 0;
			Change("Right hand: when it counts", () =>
			{
				// what each key shows now, up to and with its own layer
				List<Pose[]> before = new List<Pose[]>();
				List<float> weights = new List<float>();
				foreach (KeyValuePair<WeaponAnimLayer, AnimPoseClip> o in own)
				{
					foreach (float t in o.Key.keys)
					{
						weights.Add(LayerWeight(right, o.Value, t));
						before.Add(bones.Select(b => UpTo(o.Key, o.Value, b, t)).ToArray());
					}
				}
				SetGripBone(right, onlyOnGrip);
				int at = 0;
				foreach (KeyValuePair<WeaponAnimLayer, AnimPoseClip> o in own)
				{
					bool any = false;
					for (int k = 0; k < o.Key.keys.Count; k++, at++)
					{
						if (Mathf.Abs(LayerWeight(right, o.Value, o.Key.keys[k]) - weights[at]) < 1e-3f)
						{
							continue;
						}
						any = true;
						for (int b = 0; b < bones.Length; b++)
						{
							Sample s = SampleAt(o.Value, bones[b], o.Key.keys[k]);
							if (s != null)
							{
								SolveChange(OffsetOf(o.Key, bones[b]), o.Key, k, s, o.Value, o.Key.keys[k], before[at][b], false);
							}
						}
					}
					touched += any ? 1 : 0;
				}
			});
			return touched;
		}

		/// <summary>The bone's pose at t with every layer up to and including l.</summary>
		private Pose UpTo(WeaponAnimLayer l, AnimPoseClip clip, string bone, float t)
		{
			Sample s = SampleAt(clip, bone, t);
			if (s == null)
			{
				return new Pose(Vector3.zero, Quaternion.identity);
			}
			int last = file.animLayers.IndexOf(l);
			List<WeaponAnimOffset> stack = StackFor(clip.name, bone);
			WeaponAnimOffset own = stack.FirstOrDefault(o => o.group == l.name);
			return Apply(s.Raw, s, own != null ? stack.Take(stack.IndexOf(own) + 1) : stack.Where(o => file.animLayers.IndexOf(LayerNamed(o.group)) < last), clip, t);
		}

		/// <summary>The layers that give the left hand its own pose in the idle animation only.</summary>
		private List<WeaponAnimLayer> IdleLeftLayers()
		{
			int i = PickClip("idle_armed");
			string idle = i < 0 ? null : Exact(animPoses.clips[i].name);
			return file.animLayers.Where(l => l.name != WeaponTuning.RightLayer && l.enabled && l.clips == idle && file.animOffsets.Any(o => o.group == l.name && IsLeft(o.bone))).ToList();
		}

		private static bool IsLeft(string bone)
		{
			return bone == "weapon_L_IK_marker" || bone.Contains("HumanLDigit");
		}

		/// <summary>Is every key of the layer's left hand a copy of one of the idle layer's (pasted there)?</summary>
		private bool IsCopyOf(WeaponAnimLayer l, WeaponAnimLayer idle)
		{
			List<WeaponAnimOffset> own = file.animOffsets.Where(o => o.group == l.name && IsLeft(o.bone)).ToList();
			if (own.Count == 0 || l.keys.Count == 0 || l.local != idle.local)
			{
				return false;
			}
			return Enumerable.Range(0, l.keys.Count).All(k => Enumerable.Range(0, idle.keys.Count).Any(i => own.All(o =>
			{
				WeaponAnimOffset from = file.animOffsets.FirstOrDefault(x => x.group == idle.name && x.bone == o.bone);
				return from != null && (from.keyPositions[i] - o.keyPositions[k]).magnitude < 1e-4f && Close(from.keyRotations[i], o.keyRotations[k], 1e-3f);
			})));
		}

		/// <summary>Makes the left hand's pose in the idle animation the handguard's grip pose, which the game uses in
		/// every animation while the hand is on the handguard; the idle layer and copies of it are not needed then.</summary>
		private void IdlePoseToGrip()
		{
			ShowClip("idle_armed", 0.5f);
			RefreshPose();
			Arm arm = arms[0];
			Vector3 pos = arm.Palm.position;
			Quaternion rot = arm.Palm.rotation;
			Quaternion[] fingers = arm.Hand.Select(t => t.localRotation).ToArray();
			List<WeaponAnimLayer> idle = IdleLeftLayers();
			List<WeaponAnimLayer> copies = idle.Count != 1 ? new List<WeaponAnimLayer>() : file.animLayers.Where(l => !idle.Contains(l) && l.name != WeaponTuning.RightLayer && IsCopyOf(l, idle[0])).ToList();
			Transform[] g = activeGrip.Palm.GetComponentsInChildren<Transform>(true);
			Undo.RecordObjects(g, "Idle pose for every animation");
			activeGrip.Palm.position = pos;
			activeGrip.Palm.rotation = rot;
			for (int i = 1; i < g.Length && i < fingers.Length; i++)
			{
				g[i].localRotation = fingers[i];
			}
			Change("Idle pose for every animation", () =>
			{
				foreach (WeaponAnimLayer l in idle.Concat(copies).ToArray())
				{
					file.animOffsets.RemoveAll(o => o.group == l.name && IsLeft(o.bone));
					if (!file.animOffsets.Any(o => o.group == l.name))
					{
						file.animLayers.Remove(l);
					}
				}
			});
			RefreshPose();
			Say("Every animation now uses your idle pose while the left hand is on the handguard." +
				(copies.Count > 0 ? " Also removed its copies: " + string.Join(", ", copies.Select(l => l.name).ToArray()) + "." : "") + " Ctrl+Z brings the old layers back.");
		}

		// ---- layers and keys

		private static string Exact(string clip)
		{
			return "^" + System.Text.RegularExpressions.Regex.Escape(clip) + "$";
		}

		private bool OnClip(WeaponAnimLayer l)
		{
			return l != null && l.name != WeaponTuning.RightLayer && Clip != null && WeaponAnim.Matches(l.clips, Clip.name);
		}

		/// <summary>The picked layer when it is one of the shown animation's.</summary>
		private WeaponAnimLayer ActiveLayer
		{
			get
			{
				WeaponAnimLayer l = LayerNamed(activeLayer);
				return OnClip(l) ? l : null;
			}
		}

		/// <summary>Picks the first layer made for this animation alone. One shared with other animations has to be
		/// picked by hand: changing it here changes them too.</summary>
		private void PickLayer()
		{
			if (Clip == null || (ActiveLayer != null && ActiveLayer.clips == Exact(Clip.name)))
			{
				return;
			}
			activeLayer = file.animLayers.Where(l => OnClip(l) && l.clips == Exact(Clip.name)).Select(l => l.name).FirstOrDefault();
		}

		private WeaponAnimLayer NewLayer()
		{
			string baseName = FriendlyName(Clip.name) ?? Clip.name;
			int k = 1;
			while (file.animLayers.Any(l => l.name == baseName + " layer " + k))
			{
				k++;
			}
			float blend = 8f / (FrameCount - 1);
			WeaponAnimLayer layer = new WeaponAnimLayer { name = baseName + " layer " + k, clips = Exact(Clip.name), fadeIn = blend, fadeOut = blend, local = true };
			file.animLayers.Add(layer);
			activeLayer = layer.name;
			return layer;
		}

		/// <summary>The layer's key at clip time t (within half a frame), or -1.</summary>
		private int KeyAt(WeaponAnimLayer l, float t)
		{
			float half = 0.5f / (FrameCount - 1);
			int best = -1;
			for (int i = 0; l != null && i < l.keys.Count; i++)
			{
				if (Mathf.Abs(l.keys[i] - t) < half && (best < 0 || Mathf.Abs(l.keys[i] - t) < Mathf.Abs(l.keys[best] - t)))
				{
					best = i;
				}
			}
			return best;
		}

		/// <summary>The key at the cursor; a new one takes the layer's pose there (before the first and after the last
		/// key: that key's), so adding one between keys changes nothing yet.</summary>
		private int EnsureKey(WeaponAnimLayer l)
		{
			int k = KeyAt(l, clipTime);
			if (k >= 0)
			{
				clipTime = l.keys[k];
				return k;
			}
			k = l.keys.Count(x => x < clipTime);
			foreach (WeaponAnimOffset o in file.animOffsets.Where(x => x.group == l.name))
			{
				Vector3 p;
				Quaternion r;
				WeaponAnim.Value(o, l, clipTime, out p, out r);
				o.keyPositions.Insert(k, p);
				o.keyRotations.Insert(k, r);
			}
			l.keys.Insert(k, clipTime);
			WeaponAnim.SyncRange(l);
			return k;
		}

		private void DeleteKey(WeaponAnimLayer l, int k)
		{
			Change("Delete key", () =>
			{
				l.keys.RemoveAt(k);
				foreach (WeaponAnimOffset o in file.animOffsets.Where(x => x.group == l.name))
				{
					o.keyPositions.RemoveAt(k);
					o.keyRotations.RemoveAt(k);
				}
				if (l.keys.Count == 0)
				{
					file.animOffsets.RemoveAll(o => o.group == l.name);
				}
				WeaponAnim.SyncRange(l);
			});
		}

		private void GoToKey(int direction)
		{
			WeaponAnimLayer l = ActiveLayer;
			if (l == null)
			{
				return;
			}
			float half = 0.5f / (FrameCount - 1);
			List<float> keys = direction > 0 ? l.keys.Where(k => k > clipTime + half).ToList() : l.keys.Where(k => k < clipTime - half).Reverse().ToList();
			if (keys.Count > 0)
			{
				playing = false;
				clipTime = keys[0];
				needsRefresh = true;
			}
		}

		/// <summary>The hand back to the animation's own pose on the key at this frame (made when there is none).</summary>
		private void OriginalPose(int side)
		{
			WeaponAnimLayer l = ActiveLayer;
			if (l == null)
			{
				Say("There is no layer here: this is already the original animation.");
				return;
			}
			if (WeldsOf(Clip).Any(w => w.bone == (side == GizmoMagazine ? Magazine : HandBone(side)) && WeaponAnim.Weight(w, clipTime) > 0.5f))
			{
				Say("Here a weld holds it. Turn the weld off or delete it to get the animation's own pose back.", MessageType.Warning);
				return;
			}
			string x = side == 0 ? "L" : "R";
			Change("Original pose", () =>
			{
				int k = EnsureKey(l);
				foreach (WeaponAnimOffset o in file.animOffsets.Where(o => o.group == l.name && (side == GizmoMagazine ? o.bone == Magazine : o.bone == "weapon_" + x + "_IK_marker" || o.bone.Contains("Human" + x + "Digit"))))
				{
					o.keyPositions[k] = Vector3.zero;
					o.keyRotations[k] = Quaternion.identity;
				}
			});
		}

		private void CopyPose()
		{
			copied.Clear();
			foreach (WeaponAnimOffset o in file.animOffsets.Where(o => o.group == ActiveLayer.name))
			{
				Vector3 p;
				Quaternion r;
				WeaponAnim.Value(o, ActiveLayer, clipTime, out p, out r);
				copied[o.bone] = new Pose(p, r);
			}
			copiedLocal = ActiveLayer.local;
			Say("Copied the pose of frame " + Frame + ". Go to another frame (or animation) and paste it.");
		}

		private void PastePose()
		{
			Change("Paste pose", () =>
			{
				WeaponAnimLayer l = ActiveLayer ?? NewLayer();
				if (l.keys.Count == 0)
				{
					l.local = copiedLocal;
				}
				int k = EnsureKey(l);
				foreach (string bone in copied.Keys.Where(b => !file.animOffsets.Any(o => o.group == l.name && o.bone == b)).ToArray())
				{
					file.animOffsets.Add(new WeaponAnimOffset
					{
						group = l.name,
						bone = bone,
						keyPositions = l.keys.Select(x => Vector3.zero).ToList(),
						keyRotations = l.keys.Select(x => Quaternion.identity).ToList()
					});
				}
				foreach (WeaponAnimOffset o in file.animOffsets.Where(o => o.group == l.name))
				{
					Pose p;
					bool has = copied.TryGetValue(o.bone, out p);
					o.keyPositions[k] = has ? p.P : Vector3.zero;
					o.keyRotations[k] = has ? p.R : Quaternion.identity;
				}
			});
		}

		// ---- undo: the layers live in this window, so their state is kept as text Unity can undo

		[Serializable]
		private class AnimState
		{
			public List<WeaponAnimLayer> layers;
			public List<WeaponAnimOffset> offsets;
			public List<WeaponAnimWeld> welds;
		}

		private string StateText()
		{
			return JsonUtility.ToJson(new AnimState { layers = file.animLayers, offsets = file.animOffsets, welds = file.animWelds });
		}

		private void Change(string label, Action change)
		{
			Undo.RecordObject(this, label);
			change();
			undoState = StateText();
			dirty = true;
			needsRefresh = true;
		}

		private void OnUndoRedo()
		{
			if (!PreviewAlive)
			{
				return;
			}
			if (!string.IsNullOrEmpty(undoState) && undoState != StateText())
			{
				AnimState s = JsonUtility.FromJson<AnimState>(undoState);
				file.animLayers = s.layers;
				file.animOffsets = s.offsets;
				file.animWelds = s.welds ?? new List<WeaponAnimWeld>();
				dirty = true;
			}
			RefreshPose(); // the animated bones show the layers, whatever Unity put back on them
			Repaint();
		}

		// ---- moving hands

		/// <summary>x with Lerp(x, g, w) = shown (the game blends the left hand and its fingers onto the grip pose).</summary>
		private static Quaternion Unblend(Quaternion shown, Quaternion g, float w)
		{
			if (w < 1e-4f)
			{
				return shown;
			}
			float c = Quaternion.Dot(shown, g);
			if (c < 0f)
			{
				g = new Quaternion(-g.x, -g.y, -g.z, -g.w);
				c = -c;
			}
			float k = w * c + Mathf.Sqrt(Mathf.Max(0f, w * w * c * c - w * w + (1f - w) * (1f - w)));
			Quaternion q = new Quaternion(k * shown.x - w * g.x, k * shown.y - w * g.y, k * shown.z - w * g.z, k * shown.w - w * g.w);
			float m = Mathf.Sqrt(Quaternion.Dot(q, q));
			return m < 1e-5f ? shown : new Quaternion(q.x / m, q.y / m, q.z / m, q.w / m);
		}

		/// <summary>Where the left IK marker has to be for the hand to show at (pos, rot): near the handguard the game
		/// pulls the hand onto the grip pose, the more the closer the marker is to weapon_L_hand_marker.</summary>
		private bool LeftMarkerFor(Arm arm, Vector3 pos, Quaternion rot, out Vector3 markerPos, out Quaternion markerRot)
		{
			markerPos = pos;
			markerRot = rot;
			if (activeGrip == null || arm.HandMarker == null)
			{
				return true;
			}
			Vector3 home = arm.HandMarker.position, grip = activeGrip.Palm.position, x = arm.Ik.position;
			if ((x - home).magnitude < 0.005f)
			{
				Vector3 away = pos - grip;
				x = home + (away.sqrMagnitude > 1e-10f ? away.normalized : weaponFrame.forward) * 0.01f;
			}
			float w = 0f;
			for (int i = 0; i < 80; i++)
			{
				w = Mathf.InverseLerp(GripRange, 0f, (x - home).magnitude);
				Vector3 miss = pos - Vector3.Lerp(x, grip, w);
				if (miss.sqrMagnitude < 1e-12f)
				{
					break;
				}
				x += Vector3.ClampMagnitude(miss * 0.5f / Mathf.Max(1f - w, 0.05f), 0.03f);
			}
			w = Mathf.InverseLerp(GripRange, 0f, (x - home).magnitude);
			if (w > 0.95f)
			{
				return false;
			}
			markerPos = x;
			markerRot = Unblend(rot, activeGrip.Palm.rotation, w);
			return true;
		}

		/// <summary>The hand handle moved: the left hand on the handguard moves the grip pose; otherwise the IK marker.</summary>
		private void MoveHand(int side, Vector3 pos, Quaternion rot)
		{
			if (side == 0 && task == Task.LeftHand)
			{
				MoveGrip(pos, rot);
				return;
			}
			playing = false;
			Arm arm = arms[side];
			if (side == 0 && !LeftMarkerFor(arm, pos, rot, out pos, out rot))
			{
				Say("Here the left hand holds the handguard. Move it away first, or change how it holds it in Idle grip.", MessageType.Warning);
				needsRefresh = true;
				return;
			}
			arm.Ik.position = pos;
			arm.Ik.rotation = rot;
			DetectEdits();
			RefreshPose();
		}

		private Transform MagazineBone
		{
			get { return samples.Keys.FirstOrDefault(t => t != null && t.name == Magazine); }
		}

		private void MoveMagazine(Vector3 pos, Quaternion rot)
		{
			playing = false;
			Transform m = MagazineBone;
			m.position = pos;
			m.rotation = rot;
			DetectEdits();
			RefreshPose();
		}

		private void MoveGrip(Vector3 pos, Quaternion rot)
		{
			if (activeGrip == null)
			{
				Say("The handguard has no grip pose.", MessageType.Warning);
				return;
			}
			if (arms[0].GripWeight < 0.99f)
			{
				Say("Here the left hand is off the handguard. Press Idle under \"Check it in\" to change how it holds it, or use Animations for this moment.", MessageType.Warning);
				needsRefresh = true;
				return;
			}
			Undo.RecordObject(activeGrip.Palm, "Move left hand grip");
			activeGrip.Palm.position = pos;
			activeGrip.Palm.rotation = rot;
			dirty = true;
			RefreshPose();
		}

		/// <summary>Bends every joint after the first of the fingers (all when finger &lt; 0) by degrees in total.</summary>
		private void CurlFingers(int side, int finger, float degrees)
		{
			HandPose pose = side == GizmoGrip ? activeGrip : (arms[side] != null ? arms[side].Pose : null);
			if (pose == null)
			{
				return;
			}
			playing = false;
			if (side == GizmoGrip && arms[0].GripWeight < 0.99f)
			{
				Say("Here the left hand is off the handguard. Press Idle under \"Check it in\" to change how it holds it.", MessageType.Warning);
				return;
			}
			Vector3 axis = fingerAxis == 0 ? Vector3.right : fingerAxis == 1 ? Vector3.up : Vector3.forward;
			IEnumerable<int> which = finger < 0 ? Enumerable.Range(0, 5) : new[] { finger };
			foreach (int i in which)
			{
				Finger f = pose.Fingers[i];
				if (f == null || f.Chain.Count < 2)
				{
					continue;
				}
				if (side == GizmoGrip)
				{
					Undo.RecordObjects(f.Chain.ToArray(), degrees > 0 ? "Close fingers" : "Open fingers");
				}
				for (int k = 1; k < f.Chain.Count; k++)
				{
					f.Chain[k].localRotation = f.Chain[k].localRotation * Quaternion.AngleAxis(degrees / (f.Chain.Count - 1), axis);
				}
			}
			if (side == GizmoGrip)
			{
				dirty = true;
				RefreshPose();
				return;
			}
			DetectEdits();
			RefreshPose();
		}

		private void ResetRightHand()
		{
			int n = file.animOffsets.Count(o => o.group == WeaponTuning.RightLayer);
			if (n > 0)
			{
				Change("Reset right hand", () => file.animOffsets.RemoveAll(o => o.group == WeaponTuning.RightLayer));
			}
			Say(n > 0 ? "The right hand is back to the original animations." : "The right hand has no changes.");
		}

		/// <summary>The grip pose back to the handguard prefab as last saved.</summary>
		private void ResetGrip()
		{
			if (activeGrip == null)
			{
				return;
			}
			Instance inst = OwnerOf(activeGrip.Palm);
			GameObject asset = AssetDatabase.LoadAssetAtPath<GameObject>(inst.Prefab);
			if (asset == null)
			{
				return;
			}
			foreach (Transform t in activeGrip.Palm.GetComponentsInChildren<Transform>(true))
			{
				Transform a = WeaponTuning.Resolve(asset.transform, WeaponTuning.PathOf(t, inst.Root.transform));
				if (a != null)
				{
					Undo.RecordObject(t, "Reset left hand grip");
					t.localPosition = a.localPosition;
					t.localRotation = a.localRotation;
				}
			}
			dirty = true;
			needsRefresh = true;
			Say("The left hand grip is back to the last saved one.");
		}

		private void SetTask(Task t)
		{
			task = t;
			gizmoTurn = false;
			playing = false;
			Selection.activeTransform = null;
			switch (t)
			{
				case Task.Sights:
					gizmo = -1;
					break;
				case Task.RightHand:
					ShowClip("idle_armed", 0.5f);
					gizmo = 1;
					break;
				case Task.LeftHand:
					ShowClip("idle_armed", 0.5f);
					gizmo = GizmoGrip;
					break;
				case Task.Reloads:
					if (Clip == null || Clip.name.EndsWith("idle_armed"))
					{
						ShowClip("mag_in_0", 0.45f);
					}
					gizmo = 0;
					PickLayer();
					break;
			}
			needsRefresh = true;
		}

		private void ShowClip(string contains, float time)
		{
			int i = PickClip(contains);
			if (i >= 0)
			{
				clipIndex = i;
				SetFrame(Mathf.RoundToInt(time * (FrameCount - 1)));
			}
		}

		// ------------------------------------------------------------------------------------------------ update loop

		private void Tick()
		{
			if (!PreviewAlive)
			{
				playing = false;
				return;
			}
			double now = EditorApplication.timeSinceStartup;
			float dt = (float)Math.Min(now - lastTick, 0.1);
			lastTick = now;
			DetectEdits();
			if (playing && Clip != null)
			{
				clipTime += dt * Speeds[speedIndex] / Mathf.Max(Clip.length, 0.01f);
				if (clipTime > 1f)
				{
					if (loop)
					{
						clipTime -= Mathf.Floor(clipTime);
					}
					else
					{
						clipTime = 1f;
						playing = false;
					}
				}
				needsRefresh = true;
				Repaint();
			}
			if (activeGrip != null && activeGrip.Palm != null && activeGrip.Palm.GetComponentsInChildren<Transform>(true).Any(t => t.hasChanged))
			{
				needsRefresh = true;
				dirty = true;
			}
			if (needsRefresh)
			{
				RefreshPose();
				Repaint();
			}
		}

		// ------------------------------------------------------------------------------------------------ save / build

		private void Save()
		{
			int added = 0;
			foreach (Instance inst in instances)
			{
				GameObject asset = AssetDatabase.LoadAssetAtPath<GameObject>(inst.Prefab);
				if (asset == null || inst.Root == null)
				{
					continue;
				}
				foreach (Transform t in inst.Root.GetComponentsInChildren<Transform>(true))
				{
					if (t == inst.Root.transform || OwnerOf(t) != inst || (inst == instances[0] && IsAnimated(t)))
					{
						continue; // roots are placed by the preview; parts are their own prefabs; the clips set the animated ones
					}
					string path = WeaponTuning.PathOf(t, inst.Root.transform);
					Transform a = WeaponTuning.Resolve(asset.transform, path);
					if (a == null || !MovedSinceLoaded(LoadedKey(inst, t), t))
					{
						continue; // not touched here: a difference means the prefab was rebuilt meanwhile
					}
					SetLoaded(LoadedKey(inst, t), t);
					if (!Close(a.localPosition, t.localPosition) || !Close(a.localRotation, t.localRotation, 1e-5f))
					{
						file.records.RemoveAll(r => r.prefab == inst.Prefab && r.path == path);
						file.records.Add(new WeaponTuningRecord { prefab = inst.Prefab, path = path, position = t.localPosition, rotation = t.localRotation });
						added++;
					}
				}
			}
			WeaponTuning.SaveFile(filePath, file);
			List<string> log = new List<string>();
			WeaponTuning.Apply(file, log);
			dirty = false;
			List<string> shared = WeaponTuningShare.Members(filePath, file.animGroup);
			foreach (string other in shared)
			{
				WeaponTuningShare.Copy(filePath, other);
			}
			Say("Saved." + (shared.Count > 0 ? " " + Names(shared) + " got the same animations." : "") + (log.Count > 0 ? "\n" + string.Join("\n", log.ToArray()) : "") + " Use Build & install to try it in game.");
		}

		private static string Names(IEnumerable<string> paths)
		{
			return string.Join(", ", paths.Select(p => WeaponTuningShare.NiceName(p)).ToArray());
		}

		/// <summary>"Same animations as": links this gun with another one (and whatever that one is linked with).</summary>
		private void DrawShare()
		{
			if (shareFor != filePath || shareOthers == null)
			{
				shareFor = filePath;
				shareOthers = WeaponTuningShare.Candidates(filePath, file);
				shareMembers = WeaponTuningShare.Members(filePath, file.animGroup);
			}
			if (shareOthers.Count == 0)
			{
				return;
			}
			int now = shareMembers.Count == 0 ? 0 : 1 + Math.Max(0, shareOthers.IndexOf(shareMembers[0]));
			GUIContent[] names = new[] { new GUIContent("no other gun") }.Concat(shareOthers.Select(p => new GUIContent(WeaponTuningShare.NiceName(p)))).ToArray();
			EditorGUILayout.BeginVertical(EditorStyles.helpBox);
			int pick = EditorGUILayout.Popup(new GUIContent("Same animations as", "Both guns then always have the same idle grips and animation changes. Sights and attachment points stay each gun's own."), now, names);
			if (shareMembers.Count > 0)
			{
				Text("Linked with " + Names(shareMembers) + ": saving one updates the other" + (shareMembers.Count > 1 ? "s" : "") + ".");
			}
			EditorGUILayout.EndVertical();
			GUILayout.Space(4);
			if (pick != now)
			{
				string other = pick == 0 ? null : shareOthers[pick - 1];
				Defer(() => AskShare(other));
			}
		}

		private void AskShare(string other)
		{
			string me = WeaponTuningShare.NiceName(filePath);
			if (other == null)
			{
				Unlink();
				return;
			}
			if (shareMembers.Contains(other))
			{
				return; // linked already
			}
			string name = WeaponTuningShare.NiceName(other);
			int answer = EditorUtility.DisplayDialogComplex("Same animations", "Which animations should " + me + " and " + name +
				" both have from now on?\n\nThe idle grips and animation changes of the other one are replaced (a backup is kept in PortWork/_tuning_backups).",
				"The ones of " + name, "Cancel", "The ones of " + me);
			if (answer != 1)
			{
				Link(other, answer == 2);
			}
		}

		private void Link(string other, bool keepMine)
		{
			if (dirty)
			{
				Save();
			}
			string group = WeaponTuning.Load(other).animGroup;
			if (string.IsNullOrEmpty(group))
			{
				group = Path.GetFileName(other).Replace(".tuning.json", "");
				WeaponTuningShare.SetGroup(other, group);
			}
			WeaponTuningShare.SetGroup(filePath, group);
			List<string> members = WeaponTuningShare.Members(filePath, group);
			if (keepMine)
			{
				foreach (string m in members)
				{
					WeaponTuningShare.Backup(m);
					WeaponTuningShare.Copy(filePath, m);
				}
			}
			else
			{
				WeaponTuningShare.Backup(filePath);
				WeaponTuningShare.Copy(other, filePath);
			}
			ReloadFile();
			string otherMods = Names(members.Where(m => WeaponTuning.Load(m).guid != file.guid));
			Say(WeaponTuningShare.NiceName(filePath) + " and " + Names(members) + " now have the same animations." + (otherMods.Length > 0
				? " " + otherMods + " is in another mod: open it and press Build & install there too." : " One Build & install updates them all."));
		}

		private void Unlink()
		{
			if (dirty)
			{
				Save();
			}
			string before = Names(WeaponTuningShare.Members(filePath, file.animGroup));
			WeaponTuningShare.SetGroup(filePath, "");
			ReloadFile();
			Say("No longer linked with " + before + ". This gun keeps its animations; changes now stay here.");
		}

		/// <summary>The file changed on disk: show it in the open preview.</summary>
		private void ReloadFile()
		{
			file = null;
			activeLayer = null;
			shareOthers = null;
			dirty = false;
			FindPreview();
			dirty = false;
		}

		private void Revert()
		{
			if (!EditorUtility.DisplayDialog("Weapon Tuning", "Throw away every change since the last save?", "Revert", "Cancel"))
			{
				return;
			}
			dirty = false;
			OpenPreview();
		}

		private void BuildAndInstall()
		{
			if (string.IsNullOrEmpty(file.guid))
			{
				Say("The tuning file has no guid.", MessageType.Error);
				return;
			}
			try
			{
				EditorUtility.DisplayProgressBar("Weapon Tuning", "Build Mod " + file.guid, 0.1f);
				WeaponTuning.ApplyAll();
				string report = ReconSdkBuild.Build(file.guid);
				if (report.Contains("ERROR"))
				{
					Say("Build Mod failed:\n" + report, MessageType.Error);
					return;
				}
				string output = ReconSdkBuild.Output(file.guid);
				foreach (string path in WeaponTuning.FindFiles()) // every weapon of the mod: Build Mod leaves placeholder animations
				{
					WeaponTuningFile weapon = path == filePath ? file : WeaponTuning.Load(path);
					if (weapon == null || weapon.guid != file.guid || string.IsNullOrEmpty(weapon.animPlan))
					{
						continue;
					}
					EditorUtility.DisplayProgressBar("Weapon Tuning", "animations (python)", 0.4f);
					string bundle = Path.Combine(output, weapon.containerBundle);
					string tools = WeaponTuning.Abs(weapon.tools);
					string plan = WeaponTuning.Abs(weapon.animPlan);
					string err;
					int code = Run(weapon.python, "-I \"" + Path.Combine(tools, "with_alpha_deps.py") + "\" \"" + weapon.alphaStreamingAssets + "\" \"" +
						Path.Combine(tools, "anim_transplant.py") + "\" \"" + bundle + "\" \"" + plan + "\"", out err);
					if (code != 0)
					{
						Say("Copying the animations failed (" + code + "):\n" + err, MessageType.Error);
						return;
					}
					if (weapon.animOffsets.Count > 0 || weapon.animWelds.Count > 0 || weapon.records.Any(r => r.path.EndsWith("/aim_camera")))
					{
						EditorUtility.DisplayProgressBar("Weapon Tuning", "hand changes (python)", 0.65f);
						code = Run(weapon.python, "-I \"" + Path.Combine(tools, "anim_tune.py") + "\" apply \"" + bundle + "\" \"" + plan + "\" \"" + WeaponTuning.Abs(path) + "\"", out err);
						if (code != 0)
						{
							Say("Writing the hand changes failed (" + code + "):\n" + err, MessageType.Error);
							return;
						}
					}
					foreach (string suffix in new[] { ".placeholders", ".nooffsets" })
					{
						string backup = bundle + suffix; // kept beside the plan, out of the mod
						if (File.Exists(backup))
						{
							File.Copy(backup, Path.Combine(Path.GetDirectoryName(plan), Path.GetFileName(backup)), true);
							File.Delete(backup);
						}
					}
				}
				EditorUtility.DisplayProgressBar("Weapon Tuning", "zip", 0.8f);
				ReconSdkZip.Write(output, file.guid, Path.Combine(ReconSdk.BuildFolder, file.guid + ".zip"));
				string installed = "";
				if (!string.IsNullOrEmpty(file.serverMods) && Directory.Exists(file.serverMods))
				{
					EditorUtility.DisplayProgressBar("Weapon Tuning", "install on the server", 0.9f);
					string dst = Path.Combine(file.serverMods, file.guid);
					if (Directory.Exists(dst))
					{
						Directory.Delete(dst, true);
					}
					CopyDir(output, dst);
					installed = " Installed on the server: restart the server, log in (the game updates the mod), then restart the game.";
				}
				Say("Built." + installed);
			}
			catch (Exception e)
			{
				Say("Build & install failed: " + e.Message, MessageType.Error);
				Debug.LogException(e);
			}
			finally
			{
				EditorUtility.ClearProgressBar();
			}
		}

		private static int Run(string exe, string args, out string output)
		{
			ProcessStartInfo psi = new ProcessStartInfo(exe, args)
			{
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true,
				WorkingDirectory = WeaponTuning.SdkRoot
			};
			using (Process p = new Process { StartInfo = psi })
			{
				StringBuilder err = new StringBuilder();
				p.ErrorDataReceived += (s, e) => { if (e.Data != null) { lock (err) { err.AppendLine(e.Data); } } };
				p.Start();
				p.BeginErrorReadLine();
				string o = p.StandardOutput.ReadToEnd();
				p.WaitForExit();
				lock (err)
				{
					output = (o + "\n" + err).Trim();
				}
				Debug.Log("[WeaponTuning] " + exe + " " + args + "\n" + output);
				return p.ExitCode;
			}
		}

		private static void CopyDir(string src, string dst)
		{
			Directory.CreateDirectory(dst);
			foreach (string f in Directory.GetFiles(src))
			{
				File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
			}
			foreach (string d in Directory.GetDirectories(src))
			{
				CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
			}
		}

		// ------------------------------------------------------------------------------------------------ GUI

		private static GUIStyle wrap, big, title;

		private static void Styles()
		{
			if (wrap == null)
			{
				wrap = new GUIStyle(EditorStyles.label) { wordWrap = true };
				big = new GUIStyle(GUI.skin.button) { fontSize = 12, fixedHeight = 28 };
				title = new GUIStyle(EditorStyles.boldLabel) { fontSize = 12 };
			}
		}

		private static void Text(string s)
		{
			GUILayout.Label(s, wrap);
		}

		private void OnGUI()
		{
			Styles();
			DrawToolbar();
			if (!PreviewAlive)
			{
				GUILayout.Space(8);
				Text(files.Length == 0
					? "There is no weapon to tune yet (no *.tuning.json in the project)."
					: "Pick the weapon at the top left and click Open. It opens a new scene with the weapon and the hands (you are asked to save your current scene first).");
				DrawStatus();
				return;
			}
			GUILayout.Space(4);
			int tab = GUILayout.Toolbar(Tab, TaskNames, GUILayout.Height(28));
			if (tab != Tab)
			{
				SetTask(tab == 0 ? Task.Sights : tab == 1 ? Task.LeftHand : Task.Reloads);
			}
			GUILayout.Space(6);
			scroll = EditorGUILayout.BeginScrollView(scroll);
			if (showSettings)
			{
				DrawSettings();
			}
			else
			{
				switch (task)
				{
					case Task.Sights:
						DrawSights();
						break;
					case Task.RightHand:
					case Task.LeftHand:
						DrawIdleGrip();
						break;
					default:
						DrawReloads();
						break;
				}
			}
			EditorGUILayout.EndScrollView();
			DrawStatus();
		}

		private int Tab
		{
			get { return task == Task.Sights ? 0 : task == Task.Reloads ? 2 : 1; }
		}

		private void DrawToolbar()
		{
			EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
			if (files.Length > 0)
			{
				fileIndex = EditorGUILayout.Popup(fileIndex, files.Select(f => Path.GetFileName(f).Replace(".tuning.json", "")).ToArray(), EditorStyles.toolbarPopup, GUILayout.Width(160));
				if (GUILayout.Button(PreviewAlive ? "Reopen" : "Open", EditorStyles.toolbarButton))
				{
					Defer(OpenPreview);
				}
			}
			GUILayout.FlexibleSpace();
			if (PreviewAlive)
			{
				Color c = GUI.color;
				if (dirty)
				{
					GUI.color = new Color(1f, 0.8f, 0.3f);
				}
				if (GUILayout.Button(new GUIContent(dirty ? "Save*" : "Save", dirty ? "There are unsaved changes" : "Nothing to save"), EditorStyles.toolbarButton, GUILayout.Width(48)))
				{
					Defer(Save);
				}
				GUI.color = c;
				if (GUILayout.Button(new GUIContent("Build & install", "Save, build the mod and put it on your server"), EditorStyles.toolbarButton))
				{
					Defer(() => { Save(); BuildAndInstall(); });
				}
				showSettings = GUILayout.Toggle(showSettings, new GUIContent("Settings", "Hands, paths, attachment points, revert"), EditorStyles.toolbarButton);
			}
			EditorGUILayout.EndHorizontal();
		}

		private void DrawStatus()
		{
			if (!string.IsNullOrEmpty(status))
			{
				EditorGUILayout.HelpBox(status, statusType);
			}
		}

		/// <summary>Move / Turn buttons for a handle, Open / Close for the fingers, single fingers on request.</summary>
		private void DrawHandControls(int which, Action reset, string resetLabel)
		{
			string what = which == GizmoMagazine ? "magazine" : "hand";
			EditorGUILayout.BeginHorizontal();
			bool move = gizmo == which && !gizmoTurn, turn = gizmo == which && gizmoTurn;
			if (GUILayout.Toggle(move, "Move " + what, big) && !move)
			{
				gizmo = which;
				gizmoTurn = false;
				Selection.activeTransform = null;
				SceneView.RepaintAll();
			}
			if (GUILayout.Toggle(turn, "Turn " + what, big) && !turn)
			{
				gizmo = which;
				gizmoTurn = true;
				Selection.activeTransform = null;
				SceneView.RepaintAll();
			}
			EditorGUILayout.EndHorizontal();
			if (which != GizmoMagazine)
			{
				EditorGUILayout.BeginHorizontal();
				if (GUILayout.Button("Open fingers", big))
				{
					CurlFingers(which, -1, -fingerStep);
				}
				if (GUILayout.Button("Close fingers", big))
				{
					CurlFingers(which, -1, fingerStep);
				}
				EditorGUILayout.EndHorizontal();
				singleFingers = EditorGUILayout.Foldout(singleFingers, "One finger at a time");
			}
			if (singleFingers && which != GizmoMagazine)
			{
				for (int i = 0; i < 5; i++)
				{
					EditorGUILayout.BeginHorizontal();
					GUILayout.Label(FingerNames[i], GUILayout.Width(60));
					if (GUILayout.Button("open", EditorStyles.miniButtonLeft))
					{
						CurlFingers(which, i, -fingerStep);
					}
					if (GUILayout.Button("close", EditorStyles.miniButtonRight))
					{
						CurlFingers(which, i, fingerStep);
					}
					EditorGUILayout.EndHorizontal();
				}
				Text("You can also click a joint (the small balls) and turn it with Unity's rotate tool.");
			}
			GUILayout.Space(4);
			if (GUILayout.Button(resetLabel, EditorStyles.miniButton))
			{
				reset();
			}
		}

		// ---- Sights

		private void DrawSights()
		{
			GUILayout.Label("Line up the iron sights", title);
			Text("Move the sight point until the front sight sits in the middle of the rear sight in the picture below.");
			if (aim == null || weaponFrame == null)
			{
				EditorGUILayout.HelpBox("This model has no aim_camera.", MessageType.Warning);
				return;
			}
			Vector3 local = weaponFrame.InverseTransformPoint(aim.position);
			Vector3 before = local;
			stepIndex = EditorGUILayout.Popup("Step", stepIndex, StepNames);
			float step = Steps[stepIndex];
			EditorGUILayout.BeginHorizontal();
			GUILayout.FlexibleSpace();
			if (GUILayout.Button("Up", big, GUILayout.Width(80)))
			{
				local.z += step;
			}
			GUILayout.FlexibleSpace();
			EditorGUILayout.EndHorizontal();
			EditorGUILayout.BeginHorizontal();
			GUILayout.FlexibleSpace();
			if (GUILayout.Button("Left", big, GUILayout.Width(80)))
			{
				local.x -= step;
			}
			if (GUILayout.Button("Down", big, GUILayout.Width(80)))
			{
				local.z -= step;
			}
			if (GUILayout.Button("Right", big, GUILayout.Width(80)))
			{
				local.x += step;
			}
			GUILayout.FlexibleSpace();
			EditorGUILayout.EndHorizontal();
			if (local != before)
			{
				Undo.RecordObject(aim, "Move sight point");
				aim.position = weaponFrame.TransformPoint(local);
				dirty = true;
			}
			adsFov = EditorGUILayout.Slider("Zoom", adsFov, 5f, 60f);
			DrawAdsPreview();
		}

		private void DrawAdsPreview()
		{
			Rect r = GUILayoutUtility.GetRect(320, 240, GUILayout.ExpandWidth(true));
			if (Event.current.type != EventType.Repaint)
			{
				return;
			}
			int w = Mathf.Max(64, (int)r.width), h = Mathf.Max(64, (int)r.height);
			if (adsTexture == null || adsTexture.width != w || adsTexture.height != h)
			{
				if (adsTexture != null)
				{
					adsTexture.Release();
					DestroyImmediate(adsTexture);
				}
				adsTexture = new RenderTexture(w, h, 24) { hideFlags = HideFlags.HideAndDontSave };
			}
			if (adsCamera == null)
			{
				GameObject go = new GameObject("WeaponTuningAdsCamera") { hideFlags = HideFlags.HideAndDontSave };
				adsCamera = go.AddComponent<Camera>();
				adsCamera.enabled = false;
			}
			adsCamera.targetTexture = adsTexture;
			adsCamera.clearFlags = CameraClearFlags.SolidColor;
			adsCamera.backgroundColor = new Color(0.55f, 0.62f, 0.7f);
			adsCamera.nearClipPlane = 0.005f;
			adsCamera.farClipPlane = 50f;
			adsCamera.fieldOfView = adsFov;
			adsCamera.transform.position = aim.position;
			adsCamera.transform.rotation = Quaternion.LookRotation(-weaponFrame.up, weaponFrame.forward);
			bool handsOn = hands != null && hands.activeSelf;
			if (hands != null)
			{
				hands.SetActive(false);
			}
			adsCamera.Render();
			if (hands != null)
			{
				hands.SetActive(handsOn);
			}
			GUI.DrawTexture(r, adsTexture, ScaleMode.StretchToFill, false);
			Color c = GUI.color;
			GUI.color = new Color(1f, 0.2f, 0.2f, 0.8f);
			GUI.DrawTexture(new Rect(r.center.x - 8, r.center.y, 16, 1), EditorGUIUtility.whiteTexture);
			GUI.DrawTexture(new Rect(r.center.x, r.center.y - 8, 1, 16), EditorGUIUtility.whiteTexture);
			GUI.color = c;
		}

		// ---- Idle grip

		private void DrawIdleGrip()
		{
			DrawShare();
			GUILayout.Label("How the hands hold the gun at rest", title);
			Text("Set it once for every animation. It counts only while that hand is on its grip: it fades out as the hand leaves and comes back when the hand returns.");
			if (Clip == null)
			{
				DrawNoAnimations();
				return;
			}
			bool left = task == Task.LeftHand;
			int side = GUILayout.Toolbar(left ? 0 : 1, new[] { "Left hand", "Right hand" });
			if ((side == 0) != left)
			{
				SetTask(side == 0 ? Task.LeftHand : Task.RightHand);
				return;
			}
			if (left)
			{
				DrawIdleLeft();
			}
			else
			{
				DrawIdleRight();
			}
			GUILayout.Space(6);
			DrawCheckIn();
		}

		private void DrawIdleLeft()
		{
			if (activeGrip == null)
			{
				EditorGUILayout.HelpBox("The handguard has no grip pose.", MessageType.Info);
				return;
			}
			List<WeaponAnimLayer> own = IdleLeftLayers();
			if (own.Count > 0)
			{
				EditorGUILayout.HelpBox("\"" + own[0].name + "\" changes the left hand in the Idle animation only. Use that pose for every animation?", MessageType.Info);
				if (GUILayout.Button("Use my idle pose everywhere", big))
				{
					Defer(IdlePoseToGrip);
				}
				return;
			}
			DrawHandControls(GizmoGrip, ResetGrip, "Undo the changes since the last save");
		}

		private void DrawIdleRight()
		{
			WeaponAnimLayer right = LayerNamed(WeaponTuning.RightLayer);
			DrawHandControls(1, ResetRightHand, "Undo all right-hand changes");
			GUILayout.Space(4);
			if (right == null || !file.animOffsets.Any(o => o.group == right.name))
			{
				return;
			}
			int mode = OnlyOnGrip(right) ? 0 : 1;
			int n = EditorGUILayout.Popup("Counts", mode, new[] { "Only while on the grip", "All the time" });
			if (n != mode)
			{
				Defer(() =>
				{
					int touched = SetRightMode(n == 0);
					Say((n == 0 ? "The right hand's change now counts only while it is on the grip." : "The right hand's change now counts all the time.") +
						(touched > 0 ? " " + touched + " layer" + (touched == 1 ? "" : "s") + " adjusted so the poses you already corrected stay the same." : ""));
				});
			}
			if (mode == 1)
			{
				EditorGUILayout.HelpBox("It also moves the hand when it is off the grip, for example on the charging handle. Set it to \"Only while on the grip\" to stop that.", MessageType.Warning);
			}
		}

		/// <summary>Plays another animation to see the grip in it, and says how far the hand is on its grip.</summary>
		private void DrawCheckIn()
		{
			string[][] choices = task == Task.LeftHand
				? new[] { new[] { "idle_armed", "Idle" }, new[] { "check_0", "Mag check" }, new[] { "reload_charge_0", "Charging" }, new[] { "hands_in", "Draw" } }
				: new[] { new[] { "idle_armed", "Idle" }, new[] { "check_chamber", "Chamber check" }, new[] { "reload_charge_0", "Charging" }, new[] { "firemode_0", "Fire mode" } };
			GUILayout.Label("Check it in", EditorStyles.boldLabel);
			EditorGUILayout.BeginHorizontal();
			foreach (string[] f in choices)
			{
				bool on = Clip != null && Clip.name.EndsWith(f[0]);
				if (GUILayout.Toggle(on, f[1], EditorStyles.miniButton) && !on)
				{
					ShowClip(f[0], 0f);
					playing = f[0] != "idle_armed";
					lastTick = EditorApplication.timeSinceStartup;
				}
			}
			EditorGUILayout.EndHorizontal();
			if (!Clip.name.EndsWith("idle_armed"))
			{
				DrawTransport();
				float at = GUILayout.HorizontalSlider(clipTime, 0f, 1f);
				if (at != clipTime)
				{
					SetFrame(Mathf.RoundToInt(at * (FrameCount - 1)));
				}
				GUILayout.Space(4);
			}
			WeaponAnimLayer right = LayerNamed(WeaponTuning.RightLayer);
			float w = task == Task.LeftHand ? arms[0].GripWeight : right == null ? 1f : LayerWeight(right, Clip, clipTime);
			Text(w > 0.99f ? "The grip counts fully here." : w < 0.01f ? "The hand is off its grip here: the animation is unchanged." : "The hand is leaving or returning: the grip counts " + Mathf.RoundToInt(w * 100) + "%.");
		}

		private void DrawNoAnimations()
		{
			EditorGUILayout.HelpBox("The animations are not loaded.", MessageType.Info);
			if (GUILayout.Button("Load the animations", big))
			{
				Defer(() => LoadPoses(false));
			}
		}

		// ---- Animations

		private void DrawReloads()
		{
			DrawShare();
			GUILayout.Label("Correct a hand during an animation", title);
			if (Clip == null)
			{
				DrawNoAnimations();
				return;
			}
			DrawClipPicker();
			DrawTransport();
			DrawTimeline();
			DrawKeys();
			GUILayout.Space(8);
			DrawLayers();
			GUILayout.Space(8);
			DrawWelds();
			GUILayout.Space(8);
			GUILayout.Label("Pose at frame " + Frame, EditorStyles.boldLabel);
			int side = gizmo == 1 ? 1 : gizmo == GizmoMagazine ? 2 : 0;
			int ns = GUILayout.Toolbar(side, new[] { "Left hand", "Right hand", "Magazine" });
			if (ns != side || gizmo < 0 || gizmo == GizmoGrip)
			{
				gizmo = ns == 2 ? GizmoMagazine : ns;
				Selection.activeTransform = null;
				SceneView.RepaintAll();
			}
			DrawHandControls(gizmo, () => OriginalPose(gizmo), "Original pose at this frame");
		}

		private void DrawKeys()
		{
			WeaponAnimLayer l = ActiveLayer;
			int k = KeyAt(l, clipTime);
			int count = l == null ? 0 : l.keys.Count;
			EditorGUILayout.BeginHorizontal();
			GUI.enabled = count > 0;
			if (GUILayout.Button(new GUIContent("< Key", "Go to the key before"), EditorStyles.miniButtonLeft))
			{
				GoToKey(-1);
			}
			if (GUILayout.Button(new GUIContent("Key >", "Go to the next key"), EditorStyles.miniButtonRight))
			{
				GoToKey(1);
			}
			GUI.enabled = true;
			if (k < 0)
			{
				if (GUILayout.Button(new GUIContent("Add key", "Keep the hand as it is at this frame. Outside the keys it holds the nearest key's pose."), EditorStyles.miniButton))
				{
					playing = false;
					Change("Add key", () => EnsureKey(ActiveLayer ?? NewLayer()));
				}
			}
			else if (GUILayout.Button(new GUIContent("Delete key", "Remove the key at this frame"), EditorStyles.miniButton))
			{
				DeleteKey(l, k);
			}
			GUI.enabled = l != null && file.animOffsets.Any(o => o.group == l.name);
			if (GUILayout.Button(new GUIContent("Copy", "Copy both hands' changes at this frame"), EditorStyles.miniButtonLeft))
			{
				CopyPose();
			}
			GUI.enabled = copied.Count > 0;
			if (GUILayout.Button(new GUIContent("Paste", "Put the copied changes on a key at this frame"), EditorStyles.miniButtonRight))
			{
				playing = false;
				PastePose();
			}
			GUI.enabled = true;
			EditorGUILayout.EndHorizontal();
			Text(count == 0 ? "Go to a frame that looks wrong and move the hand: that makes the first key."
				: k >= 0 ? "On key " + (k + 1) + " of " + count + ". Between keys the hand moves smoothly from one to the next."
				: "Between keys. Moving the hand here adds a key.");
		}

		private void DrawLayers()
		{
			EditorGUILayout.BeginHorizontal();
			GUILayout.Label("Layers on this animation", EditorStyles.boldLabel);
			GUILayout.FlexibleSpace();
			if (GUILayout.Button(new GUIContent("+ Add layer", "A separate set of keys, added on top of the layers above it"), EditorStyles.miniButton))
			{
				playing = false;
				Change("Add layer", () => NewLayer());
			}
			EditorGUILayout.EndHorizontal();
			List<WeaponAnimLayer> here = file.animLayers.Where(OnClip).ToList();
			if (here.Count == 0)
			{
				Text("None yet. Moving a hand makes one.");
				return;
			}
			foreach (WeaponAnimLayer l in here)
			{
				WeaponAnimLayer layer = l;
				EditorGUILayout.BeginHorizontal();
				bool on = EditorGUILayout.Toggle(l.enabled, GUILayout.Width(16));
				if (on != l.enabled)
				{
					Change("Layer on / off", () => layer.enabled = on);
				}
				bool active = l.name == activeLayer;
				if (GUILayout.Toggle(active, l.name + "   (" + l.keys.Count + (l.keys.Count == 1 ? " key)" : " keys)"), EditorStyles.miniButton) && !active)
				{
					activeLayer = l.name;
					GUI.FocusControl(null);
				}
				if (GUILayout.Button(new GUIContent("x", "Delete this layer"), EditorStyles.miniButton, GUILayout.Width(20)))
				{
					Change("Delete layer", () =>
					{
						file.animOffsets.RemoveAll(o => o.group == layer.name);
						file.animLayers.Remove(layer);
					});
					Say("Deleted \"" + layer.name + "\" (Ctrl+Z brings it back).");
				}
				EditorGUILayout.EndHorizontal();
			}
			WeaponAnimLayer a = ActiveLayer;
			if (a == null)
			{
				Text("No layer is picked: moving a hand starts a new one.");
				return;
			}
			string name = EditorGUILayout.TextField("Name", a.name);
			if (name != a.name && name.Trim().Length > 0 && !file.animLayers.Any(l => l.name == name))
			{
				Change("Rename layer", () =>
				{
					foreach (WeaponAnimOffset o in file.animOffsets.Where(x => x.group == a.name))
					{
						o.group = name;
					}
					a.name = name;
					activeLayer = name;
				});
			}
			float fr = FrameCount - 1;
			int blend = Mathf.RoundToInt(a.fadeIn * fr);
			int nb = EditorGUILayout.IntSlider(new GUIContent("Blend (frames)", "How long the change takes to come in before the first key and to go after the last"), blend, 0, 40);
			if (nb != blend)
			{
				Change("Blend", () => a.fadeIn = a.fadeOut = nb / fr);
			}
			int scope = a.clips == "" ? 2 : a.clips == MagClips ? 1 : 0;
			int sc = EditorGUILayout.Popup("Applies to", scope, ScopeNames);
			if (sc != scope)
			{
				Change("Applies to", () => a.clips = sc == 2 ? "" : sc == 1 ? MagClips : Exact(Clip.name));
			}
			int others = animPoses.clips.Select(c => c.name).Distinct().Count(n => n != Clip.name && WeaponAnim.Matches(a.clips, n));
			if (others > 0)
			{
				EditorGUILayout.HelpBox("This layer also changes " + others + " other animation" + (others == 1 ? "" : "s") + ". To correct only this one, use + Add layer.", MessageType.Warning);
			}
		}

		private void DrawWelds()
		{
			GUILayout.Label("Weld hand and magazine", EditorStyles.boldLabel);
			int side = gizmo == 1 ? 1 : 0;
			string hand = side == 0 ? "Left hand" : "Right hand";
			EditorGUILayout.BeginHorizontal();
			if (GUILayout.Button(new GUIContent(hand + " holds magazine", "From this frame's pose on, the hand goes wherever the magazine goes"), big))
			{
				NewWeld(side, false);
			}
			if (GUILayout.Button(new GUIContent("Magazine follows " + hand.ToLowerInvariant(), "From this frame's pose on, the magazine goes wherever the hand goes"), big))
			{
				NewWeld(side, true);
			}
			EditorGUILayout.EndHorizontal();
			List<WeaponAnimWeld> here = file.animWelds.Where(w => WeldOnClip(w, Clip)).ToList();
			if (here.Count == 0)
			{
				Text("Go to a frame where the hand sits right on the magazine, then press one of these." + (side == 0 ? " For the right hand, pick it below." : ""));
				return;
			}
			float fr = FrameCount - 1;
			foreach (WeaponAnimWeld w in here)
			{
				WeaponAnimWeld weld = w;
				EditorGUILayout.BeginHorizontal();
				bool on = EditorGUILayout.Toggle(w.enabled, GUILayout.Width(16));
				if (on != w.enabled)
				{
					Change("Weld on / off", () => weld.enabled = on);
				}
				bool active = w == ActiveWeld;
				if (GUILayout.Toggle(active, WeldName(w) + "   (" + Mathf.RoundToInt(w.start * fr) + " - " + Mathf.RoundToInt(w.end * fr) + ")", EditorStyles.miniButton) && !active)
				{
					activeWeld = file.animWelds.IndexOf(w);
					GUI.FocusControl(null);
				}
				if (GUILayout.Button(new GUIContent("x", "Delete this weld"), EditorStyles.miniButton, GUILayout.Width(20)))
				{
					Change("Delete weld", () => file.animWelds.Remove(weld));
					activeWeld = -1;
					Say("Deleted the weld (Ctrl+Z brings it back).");
				}
				EditorGUILayout.EndHorizontal();
			}
			WeaponAnimWeld a = ActiveWeld;
			if (a == null)
			{
				return;
			}
			int from = Mathf.RoundToInt(a.start * fr), until = Mathf.RoundToInt(a.end * fr);
			EditorGUILayout.BeginHorizontal();
			if (GUILayout.Button(new GUIContent("Start at this frame", "Was frame " + from), EditorStyles.miniButtonLeft))
			{
				SetWeldRange(a, Frame, Mathf.Max(until, Frame));
			}
			if (GUILayout.Button(new GUIContent("End at this frame", "Was frame " + until), EditorStyles.miniButtonRight))
			{
				SetWeldRange(a, Mathf.Min(from, Frame), Frame);
			}
			EditorGUILayout.EndHorizontal();
			int blend = Mathf.RoundToInt(a.fadeIn * fr);
			int nb = EditorGUILayout.IntSlider(new GUIContent("Blend (frames)", "How long it takes to take hold before the start and to let go after the end"), blend, 0, 40);
			if (nb != blend)
			{
				Change("Weld blend", () => a.fadeIn = a.fadeOut = nb / fr);
			}
			if (a.bone != Magazine)
			{
				bool still = a.fingers.Count > 0;
				bool ns = EditorGUILayout.Toggle(new GUIContent("Keep fingers still", "The fingers stay as they are at this frame for the whole weld"), still);
				if (ns != still)
				{
					Change("Keep fingers still", () => HoldFingers(a, ns));
				}
			}
			Text(a.bone == Magazine
				? "Moving the hand takes the magazine along. Moving the magazine changes how it sits in the hand, for the whole weld."
				: "Moving the hand changes how it holds the magazine, for the whole weld. Moving the magazine takes the hand along.");
		}

		private void DrawClipPicker()
		{
			List<int> order = new List<int>();
			List<string> labels = new List<string>();
			foreach (string[] f in Friendly)
			{
				int i = PickClip(f[0]);
				if (i >= 0 && animPoses.clips[i].name.EndsWith(f[0]) && !order.Contains(i))
				{
					order.Add(i);
					labels.Add(f[1]);
				}
			}
			int split = order.Count;
			for (int i = 0; i < animPoses.clips.Count; i++)
			{
				if (!order.Contains(i))
				{
					order.Add(i);
					AnimPoseClip c = animPoses.clips[i];
					bool twin = animPoses.clips.Count(x => x.name == c.name) > 1;
					labels.Add("All animations/" + c.name + (twin ? " (" + c.bones.Count + " bones)" : ""));
				}
			}
			int sel = order.IndexOf(clipIndex);
			int n = EditorGUILayout.Popup("Animation", sel, labels.ToArray());
			if (n != sel && n >= 0)
			{
				clipIndex = order[n];
				PickLayer();
				SetFrame(Frame);
			}
		}

		private void DrawTransport()
		{
			EditorGUILayout.BeginHorizontal();
			if (GUILayout.Button(new GUIContent("<", "Previous frame (, in the Scene view)"), EditorStyles.miniButtonLeft, GUILayout.Width(28)))
			{
				SetFrame(Frame - 1);
			}
			if (GUILayout.Button(new GUIContent(playing ? "Pause" : "Play", "Space in the Scene view"), EditorStyles.miniButtonMid, GUILayout.Width(50)))
			{
				TogglePlay();
			}
			if (GUILayout.Button(new GUIContent(">", "Next frame (. in the Scene view)"), EditorStyles.miniButtonRight, GUILayout.Width(28)))
			{
				SetFrame(Frame + 1);
			}
			speedIndex = EditorGUILayout.Popup(speedIndex, SpeedNames, GUILayout.Width(52));
			GUILayout.FlexibleSpace();
			GUILayout.Label("frame " + Frame + " of " + (FrameCount - 1), EditorStyles.miniLabel);
			EditorGUILayout.EndHorizontal();
		}

		private void TogglePlay()
		{
			playing = !playing;
			lastTick = EditorApplication.timeSinceStartup;
			if (!playing)
			{
				SetFrame(Frame);
			}
			if (playing && clipTime >= 1f)
			{
				clipTime = 0f;
			}
		}

		/// <summary>Drag to scrub. The picked layer is the blue band (bright between its first and last key, pale where
		/// it blends in and out) with a square per key: drag a square to move its key. Other layers are orange lines, welds green bars with ends to drag.</summary>
		private void DrawTimeline()
		{
			AnimPoseClip clip = Clip;
			WeaponAnimLayer layer = ActiveLayer;
			List<WeaponAnimLayer> others = file.animLayers.Where(l => l != layer && l.enabled && l.keys.Count > 0 && OnClip(l)).ToList();
			List<WeaponAnimWeld> welds = file.animWelds.Where(w => WeldOnClip(w, clip)).ToList();
			float weldTop = 26f + 5f * others.Count;
			Rect r = GUILayoutUtility.GetRect(200, 34f + 5f * others.Count + 11f * welds.Count, GUILayout.ExpandWidth(true));
			r.xMin += 8;
			r.xMax -= 8;
			int id = GUIUtility.GetControlID(FocusType.Passive);
			int frames = FrameCount;
			Func<float, float> X = t => r.x + Mathf.Clamp01(t) * r.width;
			Event e = Event.current;
			bool keyed = layer != null && layer.keys.Count > 0;
			if (e.type == EventType.Repaint)
			{
				EditorGUI.DrawRect(new Rect(r.x - 6, r.y, r.width + 12, r.height), EditorGUIUtility.isProSkin ? new Color(0.16f, 0.16f, 0.16f) : new Color(0.72f, 0.72f, 0.72f));
				float y = r.y + 4, h = 16;
				float dim = layer != null && !layer.enabled ? 0.35f : 1f;
				if (keyed)
				{
					float first = layer.keys[0], last = layer.keys[layer.keys.Count - 1];
					Color solid = new Color(0.25f, 0.55f, 1f, 0.75f * dim), pale = new Color(0.25f, 0.55f, 1f, 0.3f * dim);
					EditorGUI.DrawRect(new Rect(X(first - layer.fadeIn), y + 3, X(first) - X(first - layer.fadeIn), h - 6), pale);
					EditorGUI.DrawRect(new Rect(X(last), y + 3, X(last + layer.fadeOut) - X(last), h - 6), pale);
					EditorGUI.DrawRect(new Rect(X(first), y + 3, X(last) - X(first), h - 6), solid);
				}
				for (int k = 0; k < others.Count; k++)
				{
					WeaponAnimLayer o = others[k];
					EditorGUI.DrawRect(new Rect(X(o.start - o.fadeIn), r.y + 26 + 5 * k, Mathf.Max(3f, X(o.end + o.fadeOut) - X(o.start - o.fadeIn)), 3), new Color(1f, 0.6f, 0.2f, 0.9f));
				}
				for (int k = 0; k < welds.Count; k++)
				{
					WeaponAnimWeld w = welds[k];
					float wy = r.y + weldTop + 11 * k, alpha = (w.enabled ? 1f : 0.35f) * (w == ActiveWeld ? 1f : 0.7f);
					Color solid = new Color(0.3f, 0.8f, 0.35f, 0.85f * alpha), pale = new Color(0.3f, 0.8f, 0.35f, 0.35f * alpha);
					EditorGUI.DrawRect(new Rect(X(w.start - w.fadeIn), wy + 2, X(w.start) - X(w.start - w.fadeIn), 5), pale);
					EditorGUI.DrawRect(new Rect(X(w.end), wy + 2, X(w.end + w.fadeOut) - X(w.end), 5), pale);
					EditorGUI.DrawRect(new Rect(X(w.start), wy + 2, Mathf.Max(2f, X(w.end) - X(w.start)), 5), solid);
					EditorGUI.DrawRect(new Rect(X(w.start) - 2, wy, 4, 9), Color.white);
					EditorGUI.DrawRect(new Rect(X(w.end) - 2, wy, 4, 9), Color.white);
				}
				for (int f = 0; f < frames; f += 5)
				{
					EditorGUI.DrawRect(new Rect(X(f / (float)(frames - 1)), r.yMax - (f % 10 == 0 ? 6 : 3), 1, f % 10 == 0 ? 6 : 3), new Color(0.5f, 0.5f, 0.5f));
				}
				EditorGUI.DrawRect(new Rect(X(clipTime) - 1, r.y, 2, r.height), new Color(1f, 0.25f, 0.25f));
				int now = KeyAt(layer, clipTime);
				for (int k = 0; keyed && k < layer.keys.Count; k++)
				{
					EditorGUI.DrawRect(new Rect(X(layer.keys[k]) - 5, y + 3, 10, 10), Color.black);
					EditorGUI.DrawRect(new Rect(X(layer.keys[k]) - 4, y + 4, 8, 8), k == now ? new Color(1f, 0.85f, 0.2f) : Color.white);
				}
			}
			if (keyed)
			{
				foreach (float key in layer.keys)
				{
					EditorGUIUtility.AddCursorRect(new Rect(X(key) - 5, r.y, 10, 24), MouseCursor.SlideArrow);
				}
			}
			for (int k = 0; k < welds.Count; k++)
			{
				EditorGUIUtility.AddCursorRect(new Rect(X(welds[k].start) - 5, r.y + weldTop + 11 * k - 1, 10, 11), MouseCursor.SlideArrow);
				EditorGUIUtility.AddCursorRect(new Rect(X(welds[k].end) - 5, r.y + weldTop + 11 * k - 1, 10, 11), MouseCursor.SlideArrow);
			}
			Rect hit = new Rect(r.x - 6, r.y, r.width + 12, r.height);
			float at = Mathf.Clamp01((e.mousePosition.x - r.x) / r.width);
			switch (e.GetTypeForControl(id))
			{
				case EventType.MouseDown:
					if (hit.Contains(e.mousePosition) && e.button == 0)
					{
						playing = false;
						dragKey = -1;
						for (int k = 0; keyed && e.mousePosition.y < r.y + 24 && k < layer.keys.Count; k++)
						{
							float d = Mathf.Abs(e.mousePosition.x - X(layer.keys[k]));
							if (d < 7f && (dragKey < 0 || d < Mathf.Abs(e.mousePosition.x - X(layer.keys[dragKey]))))
							{
								dragKey = k;
							}
						}
						dragWeld = -1;
						int row = Mathf.FloorToInt((e.mousePosition.y - r.y - weldTop + 1f) / 11f);
						if (row >= 0 && row < welds.Count)
						{
							activeWeld = file.animWelds.IndexOf(welds[row]);
							float ds = Mathf.Abs(e.mousePosition.x - X(welds[row].start)), de = Mathf.Abs(e.mousePosition.x - X(welds[row].end));
							if (Mathf.Min(ds, de) < 7f)
							{
								dragWeld = activeWeld;
								dragWeldEnd = de < ds || (de == ds && e.mousePosition.x >= X(welds[row].end));
							}
						}
						if (dragWeld >= 0)
						{
							SetFrame(Mathf.RoundToInt((dragWeldEnd ? welds[row].end : welds[row].start) * (frames - 1)));
						}
						else if (dragKey >= 0)
						{
							clipTime = layer.keys[dragKey];
							needsRefresh = true;
						}
						else
						{
							SetFrame(Mathf.RoundToInt(at * (frames - 1)));
						}
						GUIUtility.hotControl = id;
						GUI.FocusControl(null);
						e.Use();
					}
					break;
				case EventType.MouseDrag:
					if (GUIUtility.hotControl == id)
					{
						WeaponAnimWeld held = dragWeld >= 0 ? ActiveWeld : null;
						if (held != null)
						{
							int to = Mathf.RoundToInt(at * (frames - 1)), first = Mathf.RoundToInt(held.start * (frames - 1)), last = Mathf.RoundToInt(held.end * (frames - 1));
							to = dragWeldEnd ? Mathf.Max(to, first) : Mathf.Min(to, last);
							SetWeldRange(held, dragWeldEnd ? first : to, dragWeldEnd ? to : last);
							SetFrame(to);
						}
						else if (dragKey >= 0 && keyed && dragKey < layer.keys.Count)
						{
							MoveKey(layer, dragKey, at, frames);
						}
						else
						{
							SetFrame(Mathf.RoundToInt(at * (frames - 1)));
						}
						e.Use();
					}
					break;
				case EventType.MouseUp:
					if (GUIUtility.hotControl == id)
					{
						GUIUtility.hotControl = 0;
						e.Use();
					}
					break;
			}
		}

		/// <summary>Moves a key to the frame at t, at least a frame away from the keys beside it.</summary>
		private void MoveKey(WeaponAnimLayer l, int k, float t, int frames)
		{
			float frame = 1f / (frames - 1);
			float to = Mathf.Round(t * (frames - 1)) * frame;
			if ((k > 0 && to < l.keys[k - 1] + frame * 0.9f) || (k + 1 < l.keys.Count && to > l.keys[k + 1] - frame * 0.9f) || Mathf.Abs(to - l.keys[k]) < frame * 0.1f)
			{
				return;
			}
			Change("Move key", () =>
			{
				l.keys[k] = to;
				WeaponAnim.SyncRange(l);
				clipTime = to;
			});
		}

		// ---- Settings

		private void DrawSettings()
		{
			GUILayout.Label("Settings", title);
			EditorGUI.BeginChangeCheck();
			showHands = EditorGUILayout.Toggle("Show the hands", showHands);
			if (EditorGUI.EndChangeCheck())
			{
				Defer(() => { BuildHands(); RefreshPose(); });
			}
			string[] skins = WeaponTuningHands.FindSkins(file.alphaStreamingAssets);
			if (skins.Length > 0)
			{
				int k = Math.Max(0, Array.IndexOf(skins, file.handsSkin));
				int n = EditorGUILayout.Popup("Hands", k, skins.Select(s => Path.GetFileNameWithoutExtension(s)).ToArray());
				if (skins[n] != file.handsSkin)
				{
					file.handsSkin = skins[n];
					dirty = true;
					Defer(() => { BuildHands(); RefreshPose(); });
				}
			}
			showBones = EditorGUILayout.Toggle(new GUIContent("Show bones", "Lines and clickable joints for the hands"), showBones);
			bool fc = EditorGUILayout.Toggle(new GUIContent("Game camera", "Look from the game's first-person camera (it follows the animation)"), followCamera);
			if (fc != followCamera)
			{
				followCamera = fc;
				if (fc)
				{
					FirstPersonView();
				}
				else
				{
					FrameWeapon();
				}
			}
			fingerStep = EditorGUILayout.Slider("Finger step (degrees)", fingerStep, 1f, 20f);
			fingerAxis = EditorGUILayout.Popup(new GUIContent("Finger bend axis", "Change it if Close bends the fingers sideways"), fingerAxis, AxisNames.Select(x => new GUIContent(x)).ToArray());
			GUILayout.Space(6);
			EditorGUILayout.BeginHorizontal();
			if (GUILayout.Button(new GUIContent("Read animations again", "After the weapon was ported again")))
			{
				Defer(() => LoadPoses(true));
			}
			if (GUILayout.Button(new GUIContent("Revert to last save", "Throw away unsaved changes")))
			{
				Defer(Revert);
			}
			EditorGUILayout.EndHorizontal();
			GUILayout.Space(6);
			showPoints = EditorGUILayout.Foldout(showPoints, "Attachment points (advanced)");
			if (showPoints)
			{
				Text("Where attachments sit. Select one, move it with Unity's tools, then Save.");
				foreach (Instance inst in instances)
				{
					foreach (Transform t in inst.Root.GetComponentsInChildren<Transform>(true))
					{
						if (!t.name.StartsWith("mod_") || OwnerOf(t) != inst || (inst == instances[0] && IsAnimated(t)))
						{
							continue;
						}
						EditorGUILayout.BeginHorizontal();
						GUILayout.Label(t.name + "  (" + inst.Root.name + ")", EditorStyles.miniLabel);
						if (GUILayout.Button("Select", EditorStyles.miniButton, GUILayout.Width(52)))
						{
							gizmo = -1;
							followCamera = false;
							Selection.activeTransform = t;
							SceneView.FrameLastActiveSceneView();
						}
						EditorGUILayout.EndHorizontal();
					}
				}
			}
			GUILayout.Space(6);
			GUILayout.Label("Paths", EditorStyles.boldLabel);
			EditorGUI.BeginChangeCheck();
			file.python = EditorGUILayout.TextField("Python", file.python);
			file.alphaStreamingAssets = EditorGUILayout.TextField("Game StreamingAssets", file.alphaStreamingAssets);
			file.serverMods = EditorGUILayout.TextField("Server Mods folder", file.serverMods);
			file.animPlan = EditorGUILayout.TextField("Animation plan", file.animPlan);
			if (EditorGUI.EndChangeCheck())
			{
				dirty = true;
			}
		}

		// ------------------------------------------------------------------------------------------------ scene view

		private void OnScene(SceneView sv)
		{
			if (!PreviewAlive)
			{
				return;
			}
			Event e = Event.current;
			if (e.type == EventType.KeyDown && GUIUtility.hotControl == 0)
			{
				bool used = true;
				switch (e.keyCode)
				{
					case KeyCode.Space:
						TogglePlay();
						break;
					case KeyCode.Comma:
						SetFrame(Frame - 1);
						break;
					case KeyCode.Period:
						SetFrame(Frame + 1);
						break;
					case KeyCode.W:
						used = HandleTarget() != null;
						gizmoTurn = gizmoTurn && !used;
						break;
					case KeyCode.E:
						used = HandleTarget() != null;
						gizmoTurn = gizmoTurn || used;
						break;
					default:
						used = false;
						break;
				}
				if (used)
				{
					e.Use();
					Repaint();
				}
			}
			if (task == Task.Sights && aim != null && weaponFrame != null)
			{
				Handles.color = new Color(1f, 0.25f, 0.25f);
				Handles.DrawLine(aim.position, aim.position - weaponFrame.up * 1.0f);
			}
			if (showBones && Clip != null)
			{
				for (int s = 0; s < 2; s++)
				{
					if (arms[s] != null)
					{
						DrawSkeleton(arms[s].Pose, s == 0 ? new Color(0.3f, 0.9f, 1f) : new Color(1f, 0.4f, 0.9f), s);
					}
				}
			}
			Transform handle = HandleTarget();
			Tools.hidden = handle != null;
			if (handle != null)
			{
				EditorGUI.BeginChangeCheck();
				Vector3 pos = handle.position;
				Quaternion rot = handle.rotation;
				float size = HandleUtility.GetHandleSize(pos) * 0.6f;
				if (gizmoTurn)
				{
					rot = Handles.RotationHandle(rot, pos);
				}
				else
				{
					pos = Handles.PositionHandle(pos, Tools.pivotRotation == PivotRotation.Local ? rot : Quaternion.identity);
				}
				if (EditorGUI.EndChangeCheck())
				{
					if (gizmo == GizmoGrip)
					{
						MoveGrip(pos, rot);
					}
					else if (gizmo == GizmoMagazine)
					{
						MoveMagazine(pos, rot);
					}
					else
					{
						MoveHand(gizmo, pos, rot);
					}
				}
				Handles.color = Color.white;
				Handles.Label(pos + sv.camera.transform.up * size * 0.6f, (gizmo == GizmoMagazine ? "Magazine" : gizmo == 1 ? "Right hand" : "Left hand") + ": " + (gizmoTurn ? "turn (W to move)" : "move (E to turn)"));
			}
			DrawOverlay(sv);
		}

		/// <summary>Where the hand handle sits: the shown palm (the handguard grip pose's in the Left hand task).</summary>
		private Transform HandleTarget()
		{
			if (Clip == null || gizmo < 0 || Selection.activeTransform != null)
			{
				return null;
			}
			if (gizmo == GizmoGrip)
			{
				return activeGrip != null && arms[0] != null ? arms[0].Palm : null;
			}
			if (gizmo == GizmoMagazine)
			{
				return MagazineBone;
			}
			return arms[gizmo] != null ? arms[gizmo].Palm : null;
		}

		private void DrawOverlay(SceneView sv)
		{
			AnimPoseClip clip = Clip;
			if (clip == null)
			{
				return;
			}
			Handles.BeginGUI();
			Rect r = new Rect(8, sv.position.height - 58, 320, 32);
			GUI.Box(r, GUIContent.none);
			string what = TaskNames[Tab];
			if (task == Task.Reloads)
			{
				WeaponAnimLayer l = ActiveLayer;
				int k = KeyAt(l, clipTime);
				what = l == null ? "no layer picked" : l.name + (k >= 0 ? ", key " + (k + 1) : "");
			}
			GUI.Label(new Rect(r.x + 6, r.y + 2, r.width - 12, 16), (FriendlyName(clip.name) ?? clip.name) + "   frame " + Frame + "/" + (FrameCount - 1) + "   " + what, EditorStyles.miniBoldLabel);
			GUI.Label(new Rect(r.x + 6, r.y + 15, r.width - 12, 16), "Space play/pause    , . step a frame    W move    E turn", EditorStyles.miniLabel);
			Handles.EndGUI();
		}

		private void DrawSkeleton(HandPose p, Color color, int side)
		{
			if (p == null || p.Palm == null)
			{
				return;
			}
			Handles.color = new Color(color.r, color.g, color.b, 0.7f);
			if (Handles.Button(p.Palm.position, Quaternion.identity, 0.006f, 0.009f, Handles.SphereCap))
			{
				// the palm is moved by its handle (so the arm follows), not as a bone
				Selection.activeTransform = null;
				gizmo = side == 0 && task == Task.LeftHand ? GizmoGrip : side;
				Repaint();
			}
			foreach (Finger f in p.Fingers.Where(x => x != null))
			{
				Vector3 prev = p.Palm.position;
				for (int k = 0; k < f.Chain.Count; k++)
				{
					Handles.DrawLine(prev, f.Chain[k].position);
					if (Handles.Button(f.Chain[k].position, Quaternion.identity, 0.003f, 0.0045f, Handles.SphereCap))
					{
						Selection.activeTransform = side == 0 && task == Task.LeftHand && activeGrip != null ? GripTwin(f.Chain[k]) : f.Chain[k];
						Tools.current = Tool.Rotate;
						Repaint();
					}
					prev = f.Chain[k].position;
				}
				if (f.Chain.Count >= 2)
				{
					Vector3 dir = (f.Chain[f.Chain.Count - 1].position - f.Chain[f.Chain.Count - 2].position).normalized;
					Handles.DrawLine(prev, prev + dir * 0.016f); // the last bone has no end joint
				}
			}
		}

		/// <summary>The grip pose's bone that drives this left-hand bone (same order under the palm).</summary>
		private Transform GripTwin(Transform handBone)
		{
			int i = Array.IndexOf(arms[0].Hand, handBone);
			Transform[] g = activeGrip.Palm.GetComponentsInChildren<Transform>(true);
			return i >= 0 && i < g.Length ? g[i] : handBone;
		}

		private void OnInspectorUpdate()
		{
			if (PreviewAlive)
			{
				Repaint();
			}
		}
	}
}
