// Weapon Tuning data (Recon SDK, Unity 5.3): the <weapon>.tuning.json format, its batch use and the animation-offset
// maths shared with Tools/port08/anim_tune.py (keep WeaponAnim.Weight / KeyValue in step with window_weight / key_value).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Reconstruction.EditorTools
{
	[Serializable]
	public class WeaponTuningPart
	{
		public string slot;
		public string prefab;
	}

	/// <summary>A transform of a prefab set by hand (static: ADS camera, grip poses, attachment points).</summary>
	[Serializable]
	public class WeaponTuningRecord
	{
		public string prefab;
		public string path;
		public Vector3 position;
		public Quaternion rotation = Quaternion.identity;
	}

	/// <summary>One bone of an animation edit (Tools/port08/anim_tune.py apply): in every clip whose name matches the
	/// regex "clips" (empty: all), position + w * position (parent frame) and rotation * slerp(identity, rotation, w),
	/// w = 1 between start and end (normalised clip time) with smooth ramps of fadeIn / fadeOut. The window keeps the
	/// window fields in step with the entry's layer (group).</summary>
	[Serializable]
	public class WeaponAnimOffset
	{
		public string group = "";
		public string bone;
		public string clips = "";
		public float start;
		public float end = 1f;
		public float fadeIn;
		public float fadeOut;
		public bool enabled = true;
		/// <summary>position is in the bone's own frame (it turns with the hand), not its parent's.</summary>
		public bool local;
		/// <summary>Set: the change counts only while this IK marker is at its idle pose (gripPosition, gripRotation).</summary>
		public string gripBone = "";
		public Vector3 gripPosition;
		public Quaternion gripRotation = Quaternion.identity;
		public Vector3 position;
		public Quaternion rotation = Quaternion.identity;
		// keyframed: one value per key instead of position / rotation, smooth in between (keys: the layer's)
		public List<float> keys = new List<float>();
		public List<Vector3> keyPositions = new List<Vector3>();
		public List<Quaternion> keyRotations = new List<Quaternion>();
	}

	/// <summary>An animation layer as the window shows it: a name, the clips it applies to and its keys (normalised
	/// clip times, sorted; start / end follow the first and last). No keys: one constant change (the right hand's).</summary>
	[Serializable]
	public class WeaponAnimLayer
	{
		public string name;
		public string clips = "";
		public float start;
		public float end = 1f;
		public float fadeIn;
		public float fadeOut;
		public bool enabled = true;
		public bool local;
		/// <summary>Set: the change counts only while this IK marker is at its idle pose (gripPosition, gripRotation).</summary>
		public string gripBone = "";
		public Vector3 gripPosition;
		public Quaternion gripRotation = Quaternion.identity;
		public List<float> keys = new List<float>();
	}

	/// <summary>A bone held by another one for a while: a hand's IK marker on the magazine, or the magazine on a hand's.
	/// It keeps the pose position / rotation in the frame of "to", after every layer; w fades as a layer's does.</summary>
	[Serializable]
	public class WeaponAnimWeld
	{
		public string bone;
		public string to;
		public string clips = "";
		public float start;
		public float end = 1f;
		public float fadeIn;
		public float fadeOut;
		public bool enabled = true;
		public Vector3 position;
		public Quaternion rotation = Quaternion.identity;
		/// <summary>The hand's finger joints, held still at fingerRotations meanwhile (empty: they keep moving).</summary>
		public List<string> fingers = new List<string>();
		public List<Quaternion> fingerRotations = new List<Quaternion>();
	}

	[Serializable]
	public class WeaponTuningFile
	{
		public string weapon;
		public string guid;
		public string modelPrefab;
		public List<WeaponTuningPart> parts = new List<WeaponTuningPart>();
		// Build & install and the preview (paths relative to the SDK folder unless absolute)
		public string python = "";
		public string tools = "Tools/port08";
		public string alphaStreamingAssets = "";
		public string animPlan = "";
		public string containerBundle = "";
		public string serverMods = "";
		public string handsSkin = "assets/content/hands/usec/usec_hands_skin.bundle";
		public List<WeaponTuningRecord> records = new List<WeaponTuningRecord>();
		public List<WeaponAnimLayer> animLayers = new List<WeaponAnimLayer>();
		public List<WeaponAnimOffset> animOffsets = new List<WeaponAnimOffset>();
		public List<WeaponAnimWeld> animWelds = new List<WeaponAnimWeld>();
		/// <summary>Weapons with the same (non-empty) group share animLayers, animOffsets, animWelds and the left-hand grip pose.</summary>
		public string animGroup = "";
	}

	// ---------------------------------------------------------------------------------------------------- clip poses

	/// <summary>anim_tune.py sample output: local position/rotation of every animated transform at 30 fps.</summary>
	[Serializable]
	public class AnimPoseFile
	{
		public List<AnimPoseClip> clips = new List<AnimPoseClip>();
	}

	[Serializable]
	public class AnimPoseClip
	{
		public int index;
		public string name;
		public float length;
		public int samples;
		public List<AnimPoseBone> bones = new List<AnimPoseBone>();
	}

	[Serializable]
	public class AnimPoseBone
	{
		public string path;
		public float[] position;
		public float[] rotation;
	}

	// ---------------------------------------------------------------------------------------------------- maths

	public static class WeaponAnim
	{
		private static readonly Dictionary<string, Regex> regexes = new Dictionary<string, Regex>();

		public static bool Matches(string pattern, string clip)
		{
			if (string.IsNullOrEmpty(pattern))
			{
				return true;
			}
			Regex rx;
			if (!regexes.TryGetValue(pattern, out rx))
			{
				try
				{
					rx = new Regex(pattern);
				}
				catch (ArgumentException)
				{
					rx = null;
				}
				regexes[pattern] = rx;
			}
			return rx != null && rx.IsMatch(clip);
		}

		public static bool ValidPattern(string pattern)
		{
			try
			{
				new Regex(pattern ?? "");
				return true;
			}
			catch (ArgumentException)
			{
				return false;
			}
		}

		private static float Smooth(float x)
		{
			x = Mathf.Clamp01(x);
			return x * x * (3f - 2f * x);
		}

		public static bool IsFull(float start, float end)
		{
			return start <= 1e-6f && end >= 1f - 1e-6f;
		}

		/// <summary>Strength of an edit at normalised clip time t (anim_tune.py window_weight).</summary>
		public static float Weight(float start, float end, float fadeIn, float fadeOut, float t)
		{
			if (IsFull(start, end))
			{
				return 1f;
			}
			// gone at the clip's ends (unless a key is there): no jump from or into the next clip
			fadeIn = Mathf.Min(fadeIn, Mathf.Max(start, 0f));
			fadeOut = Mathf.Min(fadeOut, Mathf.Max(1f - end, 0f));
			if (t < start)
			{
				return fadeIn > 0f ? Smooth((t - (start - fadeIn)) / fadeIn) : 0f;
			}
			if (t <= end)
			{
				return 1f;
			}
			return fadeOut > 0f ? Smooth(1f - (t - end) / fadeOut) : 0f;
		}

		public static float Weight(WeaponAnimOffset o, float t)
		{
			return Weight(o.start, o.end, o.fadeIn, o.fadeOut, t);
		}

		public static float Weight(WeaponAnimWeld w, float t)
		{
			return Weight(w.start, w.end, w.fadeIn, w.fadeOut, t);
		}

		/// <summary>own turned the share w of the way to the rotation to (anim_tune.py blend_pose).</summary>
		public static Quaternion Blend(Quaternion own, Quaternion to, float w)
		{
			return own * Pow(Quaternion.Inverse(own) * to, w);
		}

		public static float Weight(WeaponAnimLayer l, float t)
		{
			return Weight(l.start, l.end, l.fadeIn, l.fadeOut, t);
		}

		/// <summary>1 while a hand's IK marker is at its idle spot on the gun (within 1 cm and 10 degrees), 0 once it has
		/// left (6 cm or 50 degrees): anim_tune.py on_grip.</summary>
		public static float OnGrip(Vector3 p, Quaternion r, Vector3 homeP, Quaternion homeR)
		{
			float d = Vector3.Distance(p, homeP);
			float a = 2f * Mathf.Acos(Mathf.Min(1f, Mathf.Abs(Quaternion.Dot(r, homeR)))) * Mathf.Rad2Deg;
			return Smooth(Mathf.Min((0.06f - d) / 0.05f, (50f - a) / 40f));
		}

		private static float Spline(float a, float b, float c, float d, float u)
		{
			return 0.5f * (2f * b + (c - a) * u + (2f * a - 5f * b + 4f * c - d) * u * u + (3f * b - a - 3f * c + d) * u * u * u);
		}

		/// <summary>Where t falls between the keys: the four keys around it and the share of the way (anim_tune.py
		/// key_value: held before the first key and after the last).</summary>
		private static float Span(List<float> keys, float t, out int a, out int b, out int c, out int d)
		{
			int n = keys.Count;
			if (n == 1 || t <= keys[0])
			{
				a = b = c = d = 0;
				return 0f;
			}
			if (t >= keys[n - 1])
			{
				a = b = c = d = n - 1;
				return 0f;
			}
			b = 0;
			while (b + 2 < n && keys[b + 1] <= t)
			{
				b++;
			}
			a = Mathf.Max(b - 1, 0);
			c = b + 1;
			d = Mathf.Min(b + 2, n - 1);
			float span = keys[c] - keys[b];
			return span > 1e-9f ? (t - keys[b]) / span : 0f;
		}

		public static Vector3 KeyValue(List<float> keys, List<Vector3> v, float t)
		{
			int a, b, c, d;
			float u = Span(keys, t, out a, out b, out c, out d);
			return new Vector3(Spline(v[a].x, v[b].x, v[c].x, v[d].x, u), Spline(v[a].y, v[b].y, v[c].y, v[d].y, u), Spline(v[a].z, v[b].z, v[c].z, v[d].z, u));
		}

		public static Quaternion KeyValue(List<float> keys, List<Quaternion> v, float t)
		{
			int ia, ib, ic, id;
			float u = Span(keys, t, out ia, out ib, out ic, out id);
			Quaternion b = v[ib], a = Near(v[ia], b), c = Near(v[ic], b), d = Near(v[id], b);
			Quaternion q = new Quaternion(Spline(a.x, b.x, c.x, d.x, u), Spline(a.y, b.y, c.y, d.y, u), Spline(a.z, b.z, c.z, d.z, u), Spline(a.w, b.w, c.w, d.w, u));
			float m = Mathf.Sqrt(Quaternion.Dot(q, q));
			return m < 1e-6f ? b : new Quaternion(q.x / m, q.y / m, q.z / m, q.w / m);
		}

		private static Quaternion Near(Quaternion q, Quaternion to)
		{
			return Quaternion.Dot(q, to) >= 0f ? q : new Quaternion(-q.x, -q.y, -q.z, -q.w);
		}

		/// <summary>The change o makes at normalised clip time t, before the layer's weight.</summary>
		public static void Value(WeaponAnimOffset o, WeaponAnimLayer l, float t, out Vector3 p, out Quaternion r)
		{
			bool keyed = l.keys.Count > 0 && o.keyPositions.Count == l.keys.Count && o.keyRotations.Count == l.keys.Count;
			p = keyed ? KeyValue(l.keys, o.keyPositions, t) : o.position;
			r = keyed ? KeyValue(l.keys, o.keyRotations, t) : o.rotation;
		}

		/// <summary>start / end of a keyed layer follow its keys.</summary>
		public static void SyncRange(WeaponAnimLayer l)
		{
			if (l.keys.Count > 0)
			{
				l.start = l.keys[0];
				l.end = l.keys[l.keys.Count - 1];
			}
		}

		/// <summary>slerp(identity, q, w), the way anim_tune.py qpow takes the short way round.</summary>
		public static Quaternion Pow(Quaternion q, float w)
		{
			if (q.w < 0f)
			{
				q = new Quaternion(-q.x, -q.y, -q.z, -q.w);
			}
			float s = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z);
			if (s < 1e-9f)
			{
				return Quaternion.identity;
			}
			float ang = 2f * Mathf.Atan2(s, q.w) * w;
			float k = Mathf.Sin(ang / 2f) / s;
			return new Quaternion(q.x * k, q.y * k, q.z * k, Mathf.Cos(ang / 2f));
		}
	}

	// ---------------------------------------------------------------------------------------------------- file + batch

	public static class WeaponTuning
	{
		public static string SdkRoot
		{
			get { return Path.GetDirectoryName(Application.dataPath); }
		}

		public static string Abs(string path)
		{
			if (string.IsNullOrEmpty(path))
			{
				return path;
			}
			return Path.IsPathRooted(path) ? path : Path.Combine(SdkRoot, path);
		}

		public static string[] FindFiles()
		{
			return Directory.GetFiles(Application.dataPath, "*.tuning.json", SearchOption.AllDirectories)
				.Select(p => "Assets" + p.Substring(Application.dataPath.Length).Replace('\\', '/'))
				.OrderBy(p => p).ToArray();
		}

		public static WeaponTuningFile Load(string assetPath)
		{
			WeaponTuningFile f = JsonUtility.FromJson<WeaponTuningFile>(File.ReadAllText(Abs(assetPath)));
			// edits saved before layers existed: one layer per (group, clips)
			foreach (WeaponAnimOffset o in f.animOffsets)
			{
				if (string.IsNullOrEmpty(o.group))
				{
					o.group = string.IsNullOrEmpty(o.clips) ? "All clips" : o.clips;
				}
				if (!f.animLayers.Any(l => l.name == o.group))
				{
					f.animLayers.Add(new WeaponAnimLayer { name = o.group, clips = o.clips, start = o.start, end = o.end, fadeIn = o.fadeIn, fadeOut = o.fadeOut, enabled = o.enabled });
				}
			}
			// fixes made before keys existed (one change over a range): the same change on a key at each end
			foreach (WeaponAnimLayer l in f.animLayers.Where(x => x.name != RightLayer && x.keys.Count == 0).ToArray())
			{
				WeaponAnimOffset[] own = f.animOffsets.Where(o => o.group == l.name).ToArray();
				if (own.Length == 0)
				{
					f.animLayers.Remove(l); // changes nothing
					continue;
				}
				l.keys.Add(l.start);
				if (l.end > l.start)
				{
					l.keys.Add(l.end);
				}
				foreach (WeaponAnimOffset o in own)
				{
					o.keyPositions = l.keys.Select(k => o.position).ToList();
					o.keyRotations = l.keys.Select(k => o.rotation).ToList();
				}
			}
			return f;
		}

		/// <summary>The right hand's one change for every animation: a layer without keys.</summary>
		public const string RightLayer = "Right hand (all animations)";

		/// <summary>Writes the file; every offset takes its layer's clips / keys / blend / enabled first.</summary>
		public static void SaveFile(string assetPath, WeaponTuningFile file)
		{
			foreach (WeaponAnimOffset o in file.animOffsets)
			{
				WeaponAnimLayer l = file.animLayers.FirstOrDefault(x => x.name == o.group);
				if (l != null)
				{
					WeaponAnim.SyncRange(l);
					o.keys = new List<float>(l.keys);
					o.local = l.local;
					o.gripBone = l.gripBone;
					o.gripPosition = l.gripPosition;
					o.gripRotation = l.gripRotation;
					o.clips = l.clips;
					o.start = l.start;
					o.end = l.end;
					o.fadeIn = l.fadeIn;
					o.fadeOut = l.fadeOut;
					o.enabled = l.enabled;
				}
			}
			File.WriteAllText(Abs(assetPath), JsonUtility.ToJson(file, true));
		}

		/// <summary>Path of t below root: child names joined by '/', "#n" appended when siblings share a name.</summary>
		public static string PathOf(Transform t, Transform root)
		{
			List<string> parts = new List<string>();
			while (t != null && t != root)
			{
				Transform p = t.parent;
				string name = t.name;
				if (p != null)
				{
					int same = 0, index = 0;
					for (int i = 0; i < p.childCount; i++)
					{
						Transform c = p.GetChild(i);
						if (c.name == name)
						{
							if (c == t)
							{
								index = same;
							}
							same++;
						}
					}
					if (same > 1)
					{
						name += "#" + index;
					}
				}
				parts.Add(name);
				t = p;
			}
			parts.Reverse();
			return string.Join("/", parts.ToArray());
		}

		public static Transform Resolve(Transform root, string path)
		{
			if (string.IsNullOrEmpty(path))
			{
				return root;
			}
			Transform t = root;
			foreach (string seg in path.Split('/'))
			{
				string name = seg;
				int index = 0;
				int hash = seg.LastIndexOf('#');
				if (hash > 0)
				{
					int n;
					if (int.TryParse(seg.Substring(hash + 1), out n))
					{
						name = seg.Substring(0, hash);
						index = n;
					}
				}
				Transform found = null;
				int seen = 0;
				for (int i = 0; i < t.childCount; i++)
				{
					Transform c = t.GetChild(i);
					if (c.name == name)
					{
						if (seen == index)
						{
							found = c;
							break;
						}
						seen++;
					}
				}
				if (found == null)
				{
					return null;
				}
				t = found;
			}
			return t;
		}

		/// <summary>Writes the file's records into its prefabs; returns how many transforms changed.</summary>
		public static int Apply(WeaponTuningFile file, List<string> log)
		{
			int changed = 0;
			foreach (WeaponTuningRecord r in file.records)
			{
				GameObject asset = AssetDatabase.LoadAssetAtPath<GameObject>(r.prefab);
				if (asset == null)
				{
					log.Add("missing prefab " + r.prefab);
					continue;
				}
				Transform t = Resolve(asset.transform, r.path);
				if (t == null)
				{
					log.Add("missing " + r.path + " in " + r.prefab);
					continue;
				}
				if ((t.localPosition - r.position).sqrMagnitude > 1e-12f || Quaternion.Angle(t.localRotation, r.rotation) > 1e-3f)
				{
					t.localPosition = r.position;
					t.localRotation = r.rotation;
					EditorUtility.SetDirty(t);
					EditorUtility.SetDirty(asset);
					changed++;
				}
			}
			if (changed > 0)
			{
				AssetDatabase.SaveAssets();
			}
			return changed;
		}

		/// <summary>Applies every *.tuning.json of the project (called before Build Mod in batch).</summary>
		public static void ApplyAll()
		{
			foreach (string f in FindFiles())
			{
				List<string> log = new List<string>();
				int n = Apply(Load(f), log);
				Debug.Log("[WeaponTuning] " + f + ": " + n + " transform(s) set" + (log.Count > 0 ? "\n  " + string.Join("\n  ", log.ToArray()) : ""));
			}
		}
	}
}
