// Weapon Tuning: the alpha's first-person hands in the preview (Tools/port08/hands_export.py output) skinned onto the
// weapon model's own arm bones, and the arm IK the game uses to put a palm on its target (Player.method_55: the
// TrigonometricIK chain upper arm - forearm - palm reaches the IK marker, the palm takes the marker's rotation).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace Reconstruction.EditorTools
{
	[Serializable]
	public class HandsFile
	{
		public string name;
		public string[] bones;
		public float[] vertices;
		public float[] normals;
		public float[] uv;
		public int[] boneIndices;
		public float[] boneWeights;
		public float[] bindposes;
		public List<HandsSubmesh> submeshes = new List<HandsSubmesh>();
	}

	[Serializable]
	public class HandsSubmesh
	{
		public int[] indices;
		public string texture;
	}

	public static class WeaponTuningHands
	{
		public const string ObjectName = "Hands (preview, not saved)";

		/// <summary>Builds the skinned hands from an exported folder, bound by name to the model's arm bones.
		/// Returns null (and why) when something is missing.</summary>
		public static GameObject Build(string folder, Transform model, Transform parent, out string error)
		{
			error = null;
			string json = Path.Combine(folder, "hands.json");
			if (!File.Exists(json))
			{
				error = "no " + json;
				return null;
			}
			HandsFile h = JsonUtility.FromJson<HandsFile>(File.ReadAllText(json));
			Dictionary<string, Transform> byName = new Dictionary<string, Transform>();
			foreach (Transform t in model.GetComponentsInChildren<Transform>(true))
			{
				if (!byName.ContainsKey(t.name))
				{
					byName[t.name] = t;
				}
			}
			Transform[] bones = new Transform[h.bones.Length];
			for (int i = 0; i < bones.Length; i++)
			{
				if (!byName.TryGetValue(h.bones[i], out bones[i]))
				{
					error = "the model has no " + h.bones[i];
					return null;
				}
			}
			int n = h.vertices.Length / 3;
			Mesh mesh = new Mesh { name = h.name, hideFlags = HideFlags.DontSave };
			Vector3[] v = new Vector3[n];
			Vector3[] nr = new Vector3[n];
			Vector2[] uv = new Vector2[n];
			BoneWeight[] bw = new BoneWeight[n];
			for (int i = 0; i < n; i++)
			{
				v[i] = new Vector3(h.vertices[3 * i], h.vertices[3 * i + 1], h.vertices[3 * i + 2]);
				if (h.normals != null && h.normals.Length >= 3 * n)
				{
					nr[i] = new Vector3(h.normals[3 * i], h.normals[3 * i + 1], h.normals[3 * i + 2]);
				}
				if (h.uv != null && h.uv.Length >= 2 * n)
				{
					uv[i] = new Vector2(h.uv[2 * i], h.uv[2 * i + 1]);
				}
				bw[i] = new BoneWeight
				{
					boneIndex0 = h.boneIndices[4 * i], boneIndex1 = h.boneIndices[4 * i + 1],
					boneIndex2 = h.boneIndices[4 * i + 2], boneIndex3 = h.boneIndices[4 * i + 3],
					weight0 = h.boneWeights[4 * i], weight1 = h.boneWeights[4 * i + 1],
					weight2 = h.boneWeights[4 * i + 2], weight3 = h.boneWeights[4 * i + 3]
				};
			}
			mesh.vertices = v;
			mesh.normals = nr;
			mesh.uv = uv;
			mesh.boneWeights = bw;
			Matrix4x4[] bind = new Matrix4x4[h.bindposes.Length / 16];
			for (int b = 0; b < bind.Length; b++)
			{
				Matrix4x4 m = new Matrix4x4();
				for (int r = 0; r < 4; r++)
				{
					for (int c = 0; c < 4; c++)
					{
						m[r, c] = h.bindposes[16 * b + 4 * r + c];
					}
				}
				bind[b] = m;
			}
			mesh.bindposes = bind;
			mesh.subMeshCount = h.submeshes.Count;
			Material[] mats = new Material[h.submeshes.Count];
			Shader shader = Shader.Find("Standard") ?? Shader.Find("Diffuse");
			for (int s = 0; s < h.submeshes.Count; s++)
			{
				mesh.SetTriangles(h.submeshes[s].indices, s);
				Material mat = new Material(shader) { hideFlags = HideFlags.DontSave, name = "hands " + s };
				string png = string.IsNullOrEmpty(h.submeshes[s].texture) ? null : Path.Combine(folder, h.submeshes[s].texture);
				if (png != null && File.Exists(png))
				{
					Texture2D tex = new Texture2D(2, 2) { hideFlags = HideFlags.DontSave };
					tex.LoadImage(File.ReadAllBytes(png));
					mat.mainTexture = tex;
				}
				if (mat.HasProperty("_Glossiness"))
				{
					mat.SetFloat("_Glossiness", 0.15f);
				}
				mats[s] = mat;
			}
			mesh.RecalculateBounds();
			GameObject go = new GameObject(ObjectName) { hideFlags = HideFlags.DontSave };
			go.transform.SetParent(parent, false);
			SkinnedMeshRenderer smr = go.AddComponent<SkinnedMeshRenderer>();
			smr.sharedMesh = mesh;
			smr.bones = bones;
			smr.rootBone = bones[0];
			smr.sharedMaterials = mats;
			smr.updateWhenOffscreen = true;
			return go;
		}

		/// <summary>Puts hand on (pos, rot) by turning upper (upper arm) and fore (first forearm bone), the elbow
		/// staying on the side it is on now (TrigonometricIK with the current bend).</summary>
		public static void SolveArm(Transform upper, Transform fore, Transform hand, Vector3 pos, Quaternion rot)
		{
			if (upper == null || fore == null || hand == null)
			{
				return;
			}
			Vector3 a = upper.position, b = fore.position, c = hand.position;
			float la = (b - a).magnitude, lb = (c - b).magnitude;
			Vector3 toT = pos - a;
			if (la < 1e-5f || lb < 1e-5f || toT.sqrMagnitude < 1e-10f)
			{
				return;
			}
			Vector3 dir = toT.normalized;
			float d = Mathf.Clamp(toT.magnitude, Mathf.Abs(la - lb) + 1e-4f, la + lb - 1e-4f);
			Vector3 pole = (b - a) - Vector3.Project(b - a, dir);
			if (pole.sqrMagnitude < 1e-10f)
			{
				pole = Vector3.Cross(dir, Vector3.up);
			}
			pole.Normalize();
			float cosA = Mathf.Clamp((la * la + d * d - lb * lb) / (2f * la * d), -1f, 1f);
			Vector3 elbow = a + dir * la * cosA + pole * la * Mathf.Sqrt(1f - cosA * cosA);
			upper.rotation = Quaternion.FromToRotation(b - a, elbow - a) * upper.rotation;
			b = fore.position;
			c = hand.position;
			fore.rotation = Quaternion.FromToRotation(c - b, pos - b) * fore.rotation;
			hand.rotation = rot;
		}

		/// <summary>A forearm twist bone as TwistRelax sees it: reference directions of its side axis in the parent's
		/// and the child's frame, taken in the clip's own pose (so only the twist an edit adds is spread).</summary>
		public sealed class Twist
		{
			public Transform Bone;
			public float Crossfade;
			public Vector3 InParent, InChild;
		}

		/// <summary>The twist bones between fore (Forearm1) and palm (Forearm2, Forearm3: a third and two thirds of
		/// the way, like the player's TwistRelax components), measured now.</summary>
		public static List<Twist> CaptureTwist(Transform fore, Transform palm)
		{
			List<Twist> list = new List<Twist>();
			if (fore == null || palm == null)
			{
				return list;
			}
			List<Transform> chain = new List<Transform>();
			for (Transform t = palm.parent; t != null && t != fore; t = t.parent)
			{
				chain.Insert(0, t);
			}
			for (int i = 0; i < chain.Count; i++)
			{
				Vector3 side = chain[i].rotation * Vector3.forward;
				list.Add(new Twist
				{
					Bone = chain[i],
					Crossfade = (i + 1f) / (chain.Count + 1f),
					InParent = Quaternion.Inverse(fore.rotation) * side,
					InChild = Quaternion.Inverse(palm.rotation) * side
				});
			}
			return list;
		}

		/// <summary>TwistRelax.method_0 (weight 1, twist axis X: the bone points along -X to its child).</summary>
		public static void RelaxTwist(List<Twist> list, Transform fore, Transform palm)
		{
			foreach (Twist tw in list)
			{
				if (tw.Bone == null)
				{
					continue;
				}
				Vector3 a = fore.rotation * tw.InParent;
				Vector3 b = palm.rotation * tw.InChild;
				Vector3 v = Vector3.Slerp(a, b, tw.Crossfade);
				Quaternion frame = Quaternion.LookRotation(tw.Bone.rotation * Vector3.forward, tw.Bone.rotation * Vector3.right);
				v = Quaternion.Inverse(frame) * v;
				float deg = Mathf.Atan2(v.x, v.z) * Mathf.Rad2Deg;
				Quaternion keep = palm.rotation;
				tw.Bone.rotation = Quaternion.AngleAxis(deg, tw.Bone.rotation * Vector3.right) * tw.Bone.rotation;
				palm.rotation = keep;
			}
		}

		/// <summary>The hand skins the alpha ships (StreamingAssets/Windows/assets/content/hands/...), relative paths.</summary>
		public static string[] FindSkins(string streamingAssets)
		{
			string root = Path.Combine(streamingAssets ?? "", "assets/content/hands");
			if (string.IsNullOrEmpty(streamingAssets) || !Directory.Exists(root))
			{
				return new string[0];
			}
			return Directory.GetFiles(root, "*.bundle", SearchOption.AllDirectories)
				.Where(p => !Path.GetFileName(p).Contains("watch"))
				.Select(p => p.Substring(streamingAssets.Length).Replace('\\', '/').TrimStart('/'))
				.OrderBy(p => p).ToArray();
		}
	}
}
