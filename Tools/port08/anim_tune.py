"""Weapon animation tuning (Weapon Tuning window, Recon SDK): read and offset the transform curves of a weapon's clips.

The hands on a weapon follow animated transforms (Player.method_50/55): the left hand the clips' weapon_L_IK_marker
(the handguard's GripPose takes over while weapon_L_hand_marker sits on it, i.e. outside reloads), the right hand
weapon_R_IK_marker; fingers in the clips are the Base HumanL/RDigit* bones. Moving those for one weapon means changing
its clips: an offset (position added in the bone's parent frame, rotation multiplied on the right: q' = q * r) to one
bone in every clip whose name matches a regex.

  sample: python -I with_alpha_deps.py <StreamingAssets/Windows> anim_tune.py sample <plan.json> <out.json> [regex|.] [fps]
          the source weapon's clips (plan.json "source"/"clips"), local position/rotation of every animated transform
          at <fps> (default 30, the clips' own rate), for the editor's clip preview.
  apply:  python -I anim_tune.py apply <built bundle> <plan.json> <tuning.json>
          writes tuning.json "animOffsets" ({bone, clips, position, rotation, start, end, fadeIn, fadeOut, enabled})
          into the bundle's clips (after anim_transplant.py; the bundle before is kept as <bundle>.nooffsets).
          start/end/fades are in normalised clip time (0..1); an offset with a window (not 0..1) needs one value per
          frame, so its bone's curves are moved into the dense part first (Clip.to_dense). Keyframed offsets have
          keys (times), keyPositions and keyRotations instead of position / rotation: smooth through the keys, the
          window running from the first key to the last. "local": the position is in the bone's own frame.
          "gripBone" (+ gripPosition / gripRotation, its idle pose): only while that IK marker is at its idle spot.
          "animWelds" ({bone, to, clips, position, rotation, start, end, fadeIn, fadeOut, enabled, fingers,
          fingerRotations}) come after every offset: bone keeps the fixed pose position / rotation in the frame of "to"
          (a hand's IK marker on the magazine, or the magazine on a hand's), the fingers keep fingerRotations.

Unity 5.3 clip data (m_MuscleClip.m_Clip.data): curves are numbered streamed first, then dense, then constant, in the
order of m_ClipBindingConstant.genericBindings (Transform: position 3, rotation 4, scale 3, euler 3 curves; others 1).
Streamed: frames [time, key count, keys (curve index, 4 cubic coefficients: v = ((c0*t + c1)*t + c2)*t + c3, t from
the frame's time)]; a key holds until the next key of the same curve.
"""
import json, math, os, re, shutil, struct, sys, zlib

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(os.path.dirname(HERE), "bundle_import"))

f32 = lambda u: struct.unpack("<f", struct.pack("<I", u & 0xffffffff))[0]
u32 = lambda f: struct.unpack("<I", struct.pack("<f", f))[0]


def curve_size(b):
    if b.get("isPPtrCurve"):
        return 0
    if b.get("classID", b.get("typeID")) == 4:
        return {1: 3, 2: 4, 3: 3, 4: 3}.get(b["attribute"], 1)
    return 1


class Clip:
    """The float curves of one clip typetree, editable in place."""

    def __init__(self, tree):
        self.tree = tree
        self.name = tree["m_Name"]
        mc = tree["m_MuscleClip"]
        self.start, self.stop = mc["m_StartTime"], mc["m_StopTime"]
        c = mc["m_Clip"]["data"]
        self.sc, self.dc, self.cc = c["m_StreamedClip"], c["m_DenseClip"], c["m_ConstantClip"]
        self.ns = self.sc["curveCount"]
        self.nd = self.dc["m_CurveCount"]
        self.binds = tree["m_ClipBindingConstant"]["genericBindings"]
        self.first = {}  # (path crc, attribute) -> first curve index
        i = 0
        for b in self.binds:
            if b.get("classID", b.get("typeID")) == 4 and not b.get("isPPtrCurve"):
                self.first[(b["path"], b["attribute"])] = i
            i += curve_size(b)
        self.ok = i == self.ns + self.nd + len(self.cc["data"])
        self.frames = []  # [time, [[curve, [c0..c3], word offset], ...]]
        d, pos = self.sc["data"], 0
        while pos < len(d):
            t, n = f32(d[pos]), d[pos + 1]
            keys = []
            for k in range(n):
                o = pos + 2 + 5 * k
                keys.append([d[o], [f32(d[o + 1 + j]) for j in range(4)], o])
            self.frames.append([t, keys])
            pos += 2 + 5 * n

    # ---------------------------------------------------------------- read
    def value(self, curve, t):
        if curve < self.ns:
            best = None
            for ft, keys in self.frames:
                if ft > t:
                    break
                for k in keys:
                    if k[0] == curve:
                        best = (ft, k[1])
            if best is None:
                return 0.0
            x = t - best[0] if best[0] > -1e30 else 0.0
            c = best[1]
            return ((c[0] * x + c[1]) * x + c[2]) * x + c[3]
        curve -= self.ns
        if curve < self.nd:
            n, rate, begin = self.dc["m_FrameCount"], self.dc["m_SampleRate"], self.dc["m_BeginTime"]
            s = self.dc["m_SampleArray"]
            f = min(max((t - begin) * rate, 0.0), n - 1)
            a = int(f)
            b = min(a + 1, n - 1)
            w = f - a
            return s[a * self.nd + curve] * (1 - w) + s[b * self.nd + curve] * w
        return self.cc["data"][curve - self.nd]

    def bone(self, crc, t):
        """(position or None, rotation or None) of a bound transform at time t."""
        out = []
        for attr, n in ((1, 3), (2, 4)):
            i = self.first.get((crc, attr))
            out.append(None if i is None else [self.value(i + k, t) for k in range(n)])
        if out[1] is not None:
            q = out[1]
            m = sum(v * v for v in q) ** 0.5 or 1.0
            out[1] = [v / m for v in q]
        return out

    # ---------------------------------------------------------------- write
    def _map(self, curves, fn):
        """Apply fn (list of len(curves) values -> same) to the coefficient vectors of curves (one rotation or position).
        Streamed: per frame, every coefficient rank separately (linear maps only), needs all curves keyed together."""
        streamed = [c for c in curves if c < self.ns]
        if streamed:
            if len(streamed) != len(curves):
                return "curves split between streamed and other parts"
            d = self.sc["data"]
            for ft, keys in self.frames:
                ks = {k[0]: k for k in keys}
                have = [c in ks for c in curves]
                if not any(have):
                    continue
                if not all(have):
                    return "keys of one bone at different times"
                for j in range(4):
                    vec = [ks[c][1][j] for c in curves]
                    new = fn(vec, j == 3)
                    for c, v in zip(curves, new):
                        ks[c][1][j] = v
                        d[ks[c][2] + 1 + j] = u32(v)
            return None
        for c in curves:
            if c < self.ns + self.nd:
                break
        else:
            vals = [self.cc["data"][c - self.ns - self.nd] for c in curves]
            for c, v in zip(curves, fn(vals, True)):
                self.cc["data"][c - self.ns - self.nd] = v
            return None
        if all(self.ns <= c < self.ns + self.nd for c in curves):
            s = self.dc["m_SampleArray"]
            for f in range(self.dc["m_FrameCount"]):
                vals = [s[f * self.nd + c - self.ns] for c in curves]
                for c, v in zip(curves, fn(vals, True)):
                    s[f * self.nd + c - self.ns] = v
            return None
        return "curves split between dense and constant parts"

    def offset(self, crc, pos, rot):
        msgs = []
        i = self.first.get((crc, 1))
        if i is not None and pos and any(abs(v) > 1e-9 for v in pos):
            # the constant term only: slopes stay
            e = self._map([i, i + 1, i + 2], lambda v, const: [a + b for a, b in zip(v, pos)] if const else v)
            if e:
                msgs.append("position: " + e)
        i = self.first.get((crc, 2))
        if i is not None and rot and abs(rot[3]) < 1 - 1e-9:
            # q * r is linear in q: the same map for every coefficient rank
            e = self._map([i, i + 1, i + 2, i + 3], lambda v, const: qmul(v, rot))
            if e:
                msgs.append("rotation: " + e)
        return msgs


    def fix(self, crc, pos):
        """One position over the whole clip (the sight point aim_camera: every clip carries the source weapon's)."""
        i = self.first.get((crc, 1))
        if i is None:
            return None
        return self._map([i, i + 1, i + 2], lambda v, const: list(pos) if const else [0.0, 0.0, 0.0]) or ""

    # ---------------------------------------------------------------- time windows
    def bindings_of(self, crc):
        return [bi for bi, b in enumerate(self.binds)
                if b["path"] == crc and b.get("classID", b.get("typeID")) == 4 and b["attribute"] in (1, 2) and not b.get("isPPtrCurve")]

    def to_dense(self, moves):
        """Move the curves of the bindings in moves (indices into genericBindings) into the dense part (sampled every
        frame), so a time window can weight them per frame. Bindings are reordered to keep every binding's curves
        together and the parts in order (streamed | dense | constant); per-curve arrays (m_ValueArrayDelta) follow.
        Returns True when the layout changed."""
        spans, i = [], 0
        for b in self.binds:
            n = curve_size(b)
            spans.append((i, n))
            i += n
        total, ns, nd = i, self.ns, self.nd
        old_sec = [0 if c < ns else 1 if c < ns + nd else 2 for c in range(total)]
        new_sec = list(old_sec)
        moves = set(moves)
        while True:
            for bi in moves:
                s, n = spans[bi]
                for c in range(s, s + n):
                    new_sec[c] = 1
            have_dense = 1 in new_sec
            more = set()
            for bi, (s, n) in enumerate(spans):
                secs = new_sec[s:s + n]
                if n and (secs != sorted(secs) or (have_dense and secs[0] == 0 and secs[-1] == 2)):
                    more.add(bi)
            if more <= moves:
                break
            moves |= more
        if new_sec == old_sec:
            return False
        order_b = sorted(range(len(self.binds)), key=lambda bi: (
            (new_sec[spans[bi][0]], new_sec[spans[bi][0] + spans[bi][1] - 1], bi) if spans[bi][1] else (0, 0, bi)))
        order = [c for bi in order_b for c in range(spans[bi][0], spans[bi][0] + spans[bi][1])]
        secs = [new_sec[c] for c in order]
        assert secs == sorted(secs), "curve parts out of order after the move"
        ns2, nd2 = secs.count(0), secs.count(1)
        old_floats = len(self.sc["data"]) + len(self.dc["m_SampleArray"]) + len(self.cc["data"])
        # streamed: drop the moved curves' keys, renumber the rest
        new_index = {oc: k for k, oc in enumerate(order) if secs[k] == 0}
        words = []
        for fi, (ft, keys) in enumerate(self.frames):
            kept = sorted(([new_index[k[0]], k[1]] for k in keys if k[0] in new_index), key=lambda k: k[0])
            if not kept and 0 < fi < len(self.frames) - 1:
                continue
            words += [u32(ft), len(kept)]
            for ci, co in kept:
                words += [ci] + [u32(v) for v in co]
        # dense: every frame of the clip
        rate = self.dc["m_SampleRate"] or 30.0
        frames = self.dc["m_FrameCount"]
        begin = self.dc["m_BeginTime"]
        if not frames or nd == 0:
            begin = self.start
            frames = max(frames, int(round((self.stop - self.start) * rate)) + 1, 2)
        old_s = self.dc["m_SampleArray"]
        dense_cols = [oc for k, oc in enumerate(order) if secs[k] == 1]
        samples = []
        for f in range(frames):
            t = min(begin + f / rate, self.stop)
            for oc in dense_cols:
                samples.append(old_s[f * nd + oc - ns] if (old_sec[oc] == 1 and f < self.dc["m_FrameCount"]) else self.value(oc, t))
        const = [self.cc["data"][oc - ns - nd] for k, oc in enumerate(order) if secs[k] == 2]
        mc = self.tree["m_MuscleClip"]
        delta = mc.get("m_ValueArrayDelta", [])
        if len(delta) == total:
            mc["m_ValueArrayDelta"] = [delta[oc] for oc in order]
        self.tree["m_ClipBindingConstant"]["genericBindings"] = [self.binds[bi] for bi in order_b]
        self.sc["data"] = words
        self.sc["curveCount"] = ns2
        self.dc.update({"m_CurveCount": nd2, "m_FrameCount": frames, "m_BeginTime": begin, "m_SampleRate": rate, "m_SampleArray": samples})
        self.cc["data"] = const
        new_floats = len(words) + len(samples) + len(const)
        self.tree["m_MuscleClipSize"] += 4 * (new_floats - old_floats)
        self.__init__(self.tree)
        return True

    def dense_offset(self, crc, pos, rot, weight, local=False):
        """Offset a bone whose curves are dense, weighted per frame: weight(normalised clip time) in 0..1.
        pos / rot: a constant, or a function of the normalised clip time (keyframed edits). local: pos is in the
        bone's own frame (before rot), so the offset turns with the bone: a hand moved on a magazine stays put on it
        while the clip swings both around."""
        rate, begin, nd = self.dc["m_SampleRate"], self.dc["m_BeginTime"], self.nd
        s = self.dc["m_SampleArray"]
        length = max(self.stop - self.start, 1e-6)
        own = self.first.get((crc, 2))
        if local and (own is None or not 0 <= own - self.ns <= nd - 4):
            return "no dense rotation to turn the offset with"
        for attr, n, val in ((1, 3, pos), (2, 4, rot)):
            i = self.first.get((crc, attr))
            if i is None or val is None:
                continue
            cols = [i + k - self.ns for k in range(n)]
            if any(not (0 <= c < nd) for c in cols):
                return "not dense after the move"
            for f in range(self.dc["m_FrameCount"]):
                tn = (begin + f / rate - self.start) / length
                w = weight(tn)
                if w <= 0.0:
                    continue
                x = val(tn) if callable(val) else val
                if attr == 1 and local:  # the rotation is still the one before this offset (done second)
                    x = qrot(s[f * nd + own - self.ns:f * nd + own - self.ns + 4], x)
                v = [s[f * nd + c] for c in cols]
                v = [a + w * b for a, b in zip(v, x)] if attr == 1 else qmul(v, qpow(x, w))
                for c, x in zip(cols, v):
                    s[f * nd + c] = x
        return None


def smooth(x):
    x = min(max(x, 0.0), 1.0)
    return x * x * (3 - 2 * x)


def window_weight(off):
    """Weight over the normalised clip time (0..1): 1 between start and end, smooth ramps of fadeIn / fadeOut
    outside them (the Weapon Tuning window draws the same curve)."""
    keys = off.get("keys") or []
    s, e = (keys[0], keys[-1]) if keys else (off.get("start", 0.0), off.get("end", 1.0))
    fi, fo = max(off.get("fadeIn", 0.0), 0.0), max(off.get("fadeOut", 0.0), 0.0)
    fi, fo = min(fi, max(s, 0.0)), min(fo, max(1.0 - e, 0.0))  # gone at the clip's ends: no jump into the next clip

    def w(t):
        if t < s:
            return smooth((t - (s - fi)) / fi) if fi > 0 else 0.0
        if t <= e:
            return 1.0
        return smooth(1 - (t - e) / fo) if fo > 0 else 0.0
    return w


GRIP_NEAR, GRIP_FAR = (0.01, 10.0), (0.06, 50.0)  # metres, degrees from the idle spot: fully on it / off it


def on_grip(pos, rot, home_pos, home_rot):
    """1 while a hand's IK marker is at its idle spot on the gun, 0 once it has left (WeaponAnim.OnGrip)."""
    d = math.dist(pos, home_pos)
    a = math.degrees(2 * math.acos(min(1.0, abs(sum(x * y for x, y in zip(rot, home_rot))))))
    return smooth(min((GRIP_FAR[0] - d) / (GRIP_FAR[0] - GRIP_NEAR[0]), (GRIP_FAR[1] - a) / (GRIP_FAR[1] - GRIP_NEAR[1])))


def grip_weights(clip, crc, off):
    """on_grip at every frame of the (unedited) clip for an offset with gripBone; None: the clip does not move it."""
    if (crc, 1) not in clip.first or (crc, 2) not in clip.first:
        return None
    p, q = off["gripPosition"], off["gripRotation"]
    hp, hr = [p["x"], p["y"], p["z"]], [q["x"], q["y"], q["z"], q["w"]]
    rate = clip.dc["m_SampleRate"] or 30.0
    n = int(round((clip.stop - clip.start) * rate)) + 1
    return [on_grip(*clip.bone(crc, min(clip.start + f / rate, clip.stop)), hp, hr) for f in range(n)]


def is_full(off):
    """Same offset over the whole clip: no window and no keys."""
    return not off.get("keys") and off.get("start", 0.0) <= 1e-6 and off.get("end", 1.0) >= 1 - 1e-6


def spline(a, b, c, d, u):
    """Catmull-Rom between b (u = 0) and c (u = 1)."""
    return [0.5 * (2 * q + (r - p) * u + (2 * p - 5 * q + 4 * r - w) * u * u + (3 * q - p - 3 * r + w) * u * u * u)
            for p, q, r, w in zip(a, b, c, d)]


def key_value(keys, values, t, rotation=False):
    """Value of a keyframed offset at normalised clip time t: smooth through the keys, held before the first and
    after the last (the window's weight blends it in and out there). WeaponAnim.KeyValue in the SDK is the same."""
    n = len(keys)
    if n == 1 or t <= keys[0]:
        return list(values[0])
    if t >= keys[-1]:
        return list(values[-1])
    i = max(k for k in range(n - 1) if keys[k] <= t)
    span = keys[i + 1] - keys[i]
    u = (t - keys[i]) / span if span > 1e-9 else 0.0
    vs = [list(values[max(i - 1, 0)]), list(values[i]), list(values[i + 1]), list(values[min(i + 2, n - 1)])]
    if rotation:
        vs = [v if sum(x * y for x, y in zip(v, vs[1])) >= 0 else [-x for x in v] for v in vs]
    v = spline(*vs, u)
    if rotation:
        m = (sum(x * x for x in v) ** 0.5) or 1.0
        v = [x / m for x in v]
    return v


def offset_values(off):
    """(position, rotation) of an animOffset: constants, or functions of the clip time when it has keys."""
    xyz = lambda v: [v.get("x", 0.0), v.get("y", 0.0), v.get("z", 0.0)]

    def xyzw(v):
        q = xyz(v) + [v.get("w", 1.0)]
        m = (sum(x * x for x in q) ** 0.5) or 1.0
        return [x / m for x in q]
    keys = off.get("keys") or []
    if not keys:
        return xyz(off.get("position", {})), xyzw(off.get("rotation", {}))
    ps = [xyz(v) for v in off.get("keyPositions", [])]
    rs = [xyzw(v) for v in off.get("keyRotations", [])]
    if len(ps) != len(keys) or len(rs) != len(keys):
        raise ValueError("%s in \"%s\": %d keys but %d positions / %d rotations" % (off.get("bone"), off.get("group"), len(keys), len(ps), len(rs)))
    return (lambda t: key_value(keys, ps, t)), (lambda t: key_value(keys, rs, t, True))


def qpow(q, w):
    """slerp(identity, q, w)"""
    x, y, z, qw = q
    if qw < 0:
        x, y, z, qw = -x, -y, -z, -qw
    s = (x * x + y * y + z * z) ** 0.5
    if s < 1e-9:
        return [0.0, 0.0, 0.0, 1.0]
    ang = 2 * math.atan2(s, qw) * w
    k = math.sin(ang / 2) / s
    return [x * k, y * k, z * k, math.cos(ang / 2)]


def qmul(a, b):
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    return [aw * bx + ax * bw + ay * bz - az * by, aw * by - ax * bz + ay * bw + az * bx,
            aw * bz + ax * by - ay * bx + az * bw, aw * bw - ax * bx - ay * by - az * bz]


def qrot(q, v):
    """v turned by q (normalised first: compressed curves are not exactly unit length)"""
    m = (sum(x * x for x in q) ** 0.5) or 1.0
    q = [x / m for x in q]
    return qmul(qmul(q, list(v) + [0.0]), [-q[0], -q[1], -q[2], q[3]])[:3]


def path_crcs(plan, bone):
    """crc32 of every modelPaths entry naming the bone (its last segment, or a full path)."""
    out = []
    for p in plan["modelPaths"]:
        if p == bone or p.rsplit("/", 1)[-1] == bone:
            out.append((zlib.crc32(p.encode("utf-8")) & 0xffffffff, p))
    return out


# ----------------------------------------------------------------------- welds
def blend_pose(own, pos, rot, w):
    """own (position, rotation) moved the share w of the way to (pos, rot)."""
    p, q = own
    inv = [-q[0], -q[1], -q[2], q[3]]
    return ([a + w * (b - a) for a, b in zip(p, pos)], qmul(q, qpow(qmul(inv, rot), w)))


def welded(bone, own, welds, t, busy=()):
    """Pose of a bone at normalised clip time t with the welds on it, own: {bone: its pose with the offsets}. What it
    is welded to may be welded itself; a loop falls back on the pose without welds (WeaponTuningWindow.Welded)."""
    pose = own[bone]
    for w in welds:
        if w["bone"] != bone or w["to"] in busy:
            continue
        k = window_weight(w)(t)
        if k <= 0.0:
            continue
        tp, tq = welded(w["to"], own, welds, t, busy + (bone,))
        pos, rot = offset_values(w)
        pose = blend_pose(pose, [a + b for a, b in zip(tp, qrot(tq, pos))], qmul(tq, rot), k)
    return pose


def weld_bones(plan, clip, weld):
    """{bone: path crc} of a weld in this clip, or why it cannot be applied."""
    out, parents = {}, set()
    for b in (weld["bone"], weld["to"]):
        for crc, path in path_crcs(plan, b):
            if (crc, 1) in clip.first and (crc, 2) in clip.first:
                out[b] = crc
                parents.add(path.rpartition("/")[0])
                break
        else:
            return "the clip does not move " + b
    return out if len(parents) == 1 else "%s and %s hang on different bones" % (weld["bone"], weld["to"])


def apply_welds(clip, welds, crcs, fingers):
    """Writes the welded poses into the dense curves, frame by frame. crcs: {bone: crc} of the welded bones and what
    they are welded to; fingers: [(weld, crc, rotation)]."""
    rate, begin, nd, s = clip.dc["m_SampleRate"], clip.dc["m_BeginTime"], clip.nd, clip.dc["m_SampleArray"]
    length = max(clip.stop - clip.start, 1e-6)

    def put(f, crc, attr, vals):
        i = clip.first[(crc, attr)] - clip.ns
        assert 0 <= i <= nd - len(vals), "not dense after the move"
        s[f * nd + i:f * nd + i + len(vals)] = vals
    last = {}
    for f in range(clip.dc["m_FrameCount"]):
        time = begin + f / rate
        tn = (time - clip.start) / length
        own = {b: clip.bone(crc, time) for b, crc in crcs.items()}
        for b in {w["bone"] for w in welds}:
            p, q = welded(b, own, welds, tn)
            if b in last and sum(x * y for x, y in zip(q, last[b])) < 0:  # the game blends frames component-wise
                q = [-x for x in q]
            last[b] = q
            put(f, crcs[b], 1, p)
            put(f, crcs[b], 2, q)
        for w, crc, rot in fingers:
            k = window_weight(w)(tn)
            if k > 0.0:
                q = blend_pose(([0, 0, 0], clip.bone(crc, time)[1]), [0, 0, 0], rot, k)[1]
                if crc in last and sum(x * y for x, y in zip(q, last[crc])) < 0:
                    q = [-x for x in q]
                last[crc] = q
                put(f, crc, 2, q)
            else:
                last[crc] = clip.bone(crc, time)[1]


# -------------------------------------------------------------------- commands
def cmd_sample(plan_path, out, regex="", rate=30.0):
    import UnityPy
    import export_bundle
    plan = json.load(open(plan_path, encoding="utf-8"))
    src = plan["source"]
    env = UnityPy.load(*([src] + export_bundle.manifest_deps(src, export_bundle.find_streaming_root(src))))
    by_key = {export_bundle.Exporter.key_of(o.assets_file.name, o.path_id): o for o in env.objects}
    crc_path = {zlib.crc32(p.encode("utf-8")) & 0xffffffff: p for p in plan["modelPaths"]}
    rx = re.compile(regex) if regex and regex not in (".", "*") else None
    # every animated transform: the clips also move the gun itself (Weapon_root_anim tilts it in reloads), the bolt...
    wanted = lambda p: True
    rnd = lambda vs: [round(v, 5) for v in vs]
    clips = []
    for i, info in enumerate(plan["clips"]):
        if rx and not rx.search(info["name"]):
            continue
        o = by_key.get(info["key"])
        if o is None:
            continue
        c = Clip(o.read_typetree())
        if not c.ok:
            continue
        length = max(c.stop - c.start, 1e-4)
        n = max(2, int(round(length * rate)) + 1)  # the clips' own frames (dense curves are 30 fps)
        times = [c.start + length * k / (n - 1) for k in range(n)]
        bones = []
        for crc, p in crc_path.items():
            if not wanted(p) or ((crc, 1) not in c.first and (crc, 2) not in c.first):
                continue
            ps, rs = [], []
            for t in times:
                pv, rv = c.bone(crc, t)
                ps.extend(rnd(pv or []))
                rs.extend(rnd(rv or []))
            bones.append({"path": p, "position": ps, "rotation": rs})
        clips.append({"index": i, "name": info["name"], "length": length, "samples": n, "bones": bones})
    json.dump({"clips": clips}, open(out, "w", encoding="utf-8"))
    print("sampled %d clip(s) into %s" % (len(clips), out))


def cmd_apply(bundle, plan_path, tuning_path):
    import UnityPy
    plan = json.load(open(plan_path, encoding="utf-8"))
    tuning = json.load(open(tuning_path, encoding="utf-8"))
    offsets = tuning.get("animOffsets", [])
    welds = [w for w in tuning.get("animWelds", []) if w.get("enabled", True)]
    # static changes of bones the clips also set would be overwritten by them: the sight point goes into the clips
    fixed = {r["path"].rsplit("/", 1)[-1]: [r["position"][a] for a in "xyz"] for r in tuning.get("records", [])
             if r["path"].rsplit("/", 1)[-1] in ("aim_camera", "mod_muzzle", "fireport")}
    if not offsets and not welds and not fixed:
        print("no animOffsets in %s" % tuning_path)
        return
    keep = bundle + ".nooffsets"
    shutil.copy2(bundle, keep)
    env = UnityPy.load(keep)
    total = 0
    for o in env.objects:
        if o.type.name != "AnimationClip":
            continue
        tree = o.read_typetree()
        c = Clip(tree)
        if not c.ok:
            print("%s: curve count does not match its bindings; left alone" % c.name)
            continue
        changed = 0
        matching = [off for off in offsets if off.get("enabled", True) and (not off.get("clips") or re.search(off["clips"], c.name))]
        for bone, pos in fixed.items():
            for crc, path in path_crcs(plan, bone):
                e = c.fix(crc, pos)
                if e:
                    print("%s %s: %s (skipped)" % (c.name, bone, e))
                elif e is not None:
                    changed += 1
        # idle-grip changes: only while that hand is on its grip, measured on the clip before any change
        grip = {}
        for off in list(matching):
            if not off.get("gripBone"):
                continue
            w = None
            for crc, path in path_crcs(plan, off["gripBone"]):
                w = w or grip_weights(c, crc, off)
            if w is None or max(w) <= 0.0:
                matching.remove(off)
            elif min(w) < 0.9999:
                grip[id(off)] = w
        # bones with a time window: dense first (one value per frame)
        moves = set()
        for off in matching:
            if not is_full(off) or id(off) in grip:
                for crc, path in path_crcs(plan, off["bone"]):
                    moves |= set(c.bindings_of(crc))
        # welds: what is welded and what it is welded to get one value per frame, so they move as one between frames too
        here, crcs, fingers = [], {}, []
        for weld in welds:
            if weld.get("clips") and not re.search(weld["clips"], c.name):
                continue
            bones = weld_bones(plan, c, weld)
            if isinstance(bones, str):
                print("%s weld: %s (skipped)" % (c.name, bones))
                continue
            here.append(weld)
            crcs.update(bones)
            for bone, q in zip(weld.get("fingers", []), weld.get("fingerRotations", [])):
                fingers += [(weld, crc, offset_values({"rotation": q})[1]) for crc, path in path_crcs(plan, bone) if (crc, 2) in c.first]
        for crc in list(crcs.values()) + [x[1] for x in fingers]:
            moves |= set(c.bindings_of(crc))
        if moves and c.to_dense(moves):
            changed += 1
        for off in matching:
            pos, rot = offset_values(off)
            for crc, path in path_crcs(plan, off["bone"]):
                if (crc, 1) not in c.first and (crc, 2) not in c.first:
                    continue
                if id(off) in grip:
                    w, per = grip[id(off)], (c.stop - c.start) * (c.dc["m_SampleRate"] or 30.0)
                    e = c.dense_offset(crc, pos, rot, lambda t: w[min(max(int(round(t * per)), 0), len(w) - 1)], off.get("local", False))
                    msgs = [e] if e else []
                elif is_full(off):
                    msgs = c.offset(crc, pos, rot)
                else:
                    e = c.dense_offset(crc, pos, rot, window_weight(off), off.get("local", False))
                    msgs = [e] if e else []
                for m in msgs:
                    print("%s %s: %s (skipped)" % (c.name, off["bone"], m))
                changed += 1
        if here:
            apply_welds(c, here, crcs, fingers)
            changed += 1
        if changed:
            o.save_typetree(tree)
            total += 1
    with open(bundle, "wb") as f:
        f.write(env.file.save(packer="original"))
    print("animOffsets: %d offset(s) and %d weld(s) applied to %d clip(s) of %s" % (len(offsets), len(welds), total, bundle))


if __name__ == "__main__":
    a = sys.argv[1:]
    if a and a[0] == "sample":
        cmd_sample(a[1], a[2], a[3] if len(a) > 3 else "", float(a[4]) if len(a) > 4 else 30.0)
    elif a and a[0] == "apply":
        cmd_apply(a[1], a[2], a[3])
    else:
        print(__doc__)
        sys.exit(2)
