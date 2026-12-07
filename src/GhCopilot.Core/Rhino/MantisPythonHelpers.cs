namespace GhCopilot.Core.Rhino
{
    /// <summary>
    /// Pre-injected RhinoCommon geometry helper library ('mh') exposed inside every
    /// Mantis run_rhino_python execution so the agent can write compact 15-line scripts
    /// with local-origin precision, fast solid hollow sections, and attribute-safe replacement.
    /// </summary>
    public static class MantisPythonHelpers
    {
        public static string BuildPreamble()
        {
            return @"
class _MantisHelpers(object):
    def get_breps(self, ids):
        out = []
        if ids is None:
            return out
        for item in ids:
            obj = item if isinstance(item, Rhino.DocObjects.RhinoObject) else None
            if obj is None:
                try:
                    g = item if isinstance(item, System.Guid) else System.Guid.Parse(str(item))
                    obj = doc.Objects.FindId(g)
                except Exception:
                    obj = None
            if obj is None or obj.IsDeleted or obj.Geometry is None:
                continue
            geom = obj.Geometry
            if isinstance(geom, rg.Brep):
                out.append((obj, geom))
            elif hasattr(geom, 'ToBrep'):
                b = geom.ToBrep()
                if b is not None:
                    out.append((obj, b))
        return out

    def center_of(self, geoms):
        bb = rg.BoundingBox.Unset
        for g in (geoms or []):
            if g is None:
                continue
            box = g.GetBoundingBox(False) if hasattr(g, 'GetBoundingBox') else rg.BoundingBox.Unset
            if box.IsValid:
                bb = rg.BoundingBox.Union(bb, box) if bb.IsValid else box
        return bb.Center if bb.IsValid else rg.Point3d.Origin

    def to_origin(self, breps):
        clones = []
        for b in (breps or []):
            if b is None:
                continue
            dup = b.DuplicateBrep() if isinstance(b, rg.Brep) else b.Duplicate()
            if dup is not None:
                clones.append(dup)
        c = self.center_of(clones)
        vec = rg.Vector3d(-c.X, -c.Y, -c.Z)
        xf = rg.Transform.Translation(vec)
        for g in clones:
            g.Transform(xf)
        return clones, vec

    def from_origin(self, geoms, offset_vec):
        xf = rg.Transform.Translation(-offset_vec)
        out = []
        for g in (geoms or []):
            if g is None:
                continue
            g.Transform(xf)
            out.append(g)
        return out

    def _sweep_closed_profile(self, rail, curves, tol, cap_planar=True):
        if not curves or rail is None:
            return None
        parts = rg.Brep.CreateFromSweep(rail, curves, rail.IsClosed, tol)
        if not parts or len(parts) == 0:
            return None
        if len(parts) == 1:
            b = parts[0]
        else:
            joined = rg.Brep.JoinBreps(parts, tol)
            b = joined[0] if joined and len(joined) > 0 else parts[0]
        if cap_planar and not rail.IsClosed and not b.IsSolid:
            capped = b.CapPlanarHoles(tol)
            if capped is not None:
                b = capped
        return b

    def _naked_loops(self, brep, tol):
        if brep is None:
            return []
        naked_edges = [e.DuplicateCurve() for e in brep.Edges if e.Valence == rg.EdgeAdjacency.Naked]
        if not naked_edges:
            return []
        joined = rg.Curve.JoinCurves(naked_edges, tol * 2.0)
        return list(joined) if joined else []

    def _join_annular_hollow(self, outer_wall, inner_wall, tol):
        if outer_wall is None or inner_wall is None:
            return None
        iw = inner_wall.DuplicateBrep()
        iw.Flip()
        outer_loops = self._naked_loops(outer_wall, tol)
        inner_loops = self._naked_loops(iw, tol)
        pieces = [outer_wall, iw]
        if outer_loops and len(outer_loops) == len(inner_loops):
            for ol in outer_loops:
                oc = ol.PointAtStart
                best_il = None
                best_d = 1e18
                for il in inner_loops:
                    d = oc.DistanceTo(il.PointAtStart)
                    if d < best_d:
                        best_d = d
                        best_il = il
                if best_il is not None:
                    caps = rg.Brep.CreatePlanarBreps([ol, best_il], tol)
                    if caps:
                        for c in caps:
                            pieces.append(c)
        joined = rg.Brep.JoinBreps(pieces, tol)
        if joined and len(joined) == 1 and joined[0].IsValid and joined[0].IsSolid:
            if joined[0].SolidOrientation == rg.BrepSolidOrientation.Inward:
                joined[0].Flip()
            return joined[0]
        return None

    def make_hollow_rhs(self, rail, width, height, thickness, tol=None):
        if rail is None or thickness <= 0 or width <= 2.0 * thickness or height <= 2.0 * thickness:
            return None
        t = tol if tol is not None else max(doc.ModelAbsoluteTolerance, 1e-3)
        ok, plane = rail.PerpendicularFrameAt(rail.Domain.Min)
        if not ok:
            t_vec = rail.TangentAtStart
            plane = rg.Plane(rail.PointAtStart, t_vec)
        hw, hh = width * 0.5, height * 0.5
        ihw, ihh = (width - 2.0 * thickness) * 0.5, (height - 2.0 * thickness) * 0.5
        outer_crv = rg.Rectangle3d(plane, rg.Interval(-hw, hw), rg.Interval(-hh, hh)).ToNurbsCurve()
        inner_crv = rg.Rectangle3d(plane, rg.Interval(-ihw, ihw), rg.Interval(-ihh, ihh)).ToNurbsCurve()
        if rail.IsClosed:
            outer_wall = self._sweep_closed_profile(rail, [outer_crv], t, cap_planar=True)
            inner_wall = self._sweep_closed_profile(rail, [inner_crv], t, cap_planar=True)
            if outer_wall is None or inner_wall is None:
                return None
            inner_wall.Flip()
            joined = rg.Brep.JoinBreps([outer_wall, inner_wall], t)
            if joined and len(joined) == 1 and joined[0].IsValid:
                if joined[0].SolidOrientation == rg.BrepSolidOrientation.Inward:
                    joined[0].Flip()
                return joined[0]
        else:
            outer_wall = self._sweep_closed_profile(rail, [outer_crv], t, cap_planar=False)
            inner_wall = self._sweep_closed_profile(rail, [inner_crv], t, cap_planar=False)
            fast_solid = self._join_annular_hollow(outer_wall, inner_wall, t)
            if fast_solid is not None:
                return fast_solid
        outer_brep = self._sweep_closed_profile(rail, [outer_crv], t, cap_planar=True)
        inner_brep = self._sweep_closed_profile(rail, [inner_crv], t, cap_planar=True)
        if outer_brep is None or inner_brep is None:
            return None
        diff = rg.Brep.CreateBooleanDifference(outer_brep, inner_brep, t)
        if diff and len(diff) > 0:
            return diff[0]
        return outer_brep

    def make_hollow_chs(self, rail, outer_diam, thickness, tol=None):
        if rail is None or thickness <= 0 or outer_diam <= 2.0 * thickness:
            return None
        t = tol if tol is not None else max(doc.ModelAbsoluteTolerance, 1e-3)
        ok, plane = rail.PerpendicularFrameAt(rail.Domain.Min)
        if not ok:
            plane = rg.Plane(rail.PointAtStart, rail.TangentAtStart)
        r_out = outer_diam * 0.5
        r_in = r_out - thickness
        c_out = rg.Circle(plane, r_out).ToNurbsCurve()
        c_in = rg.Circle(plane, r_in).ToNurbsCurve()
        if rail.IsClosed:
            outer_wall = self._sweep_closed_profile(rail, [c_out], t, cap_planar=True)
            inner_wall = self._sweep_closed_profile(rail, [c_in], t, cap_planar=True)
            if outer_wall is None or inner_wall is None:
                return None
            inner_wall.Flip()
            joined = rg.Brep.JoinBreps([outer_wall, inner_wall], t)
            if joined and len(joined) == 1 and joined[0].IsValid:
                if joined[0].SolidOrientation == rg.BrepSolidOrientation.Inward:
                    joined[0].Flip()
                return joined[0]
        else:
            outer_wall = self._sweep_closed_profile(rail, [c_out], t, cap_planar=False)
            inner_wall = self._sweep_closed_profile(rail, [c_in], t, cap_planar=False)
            fast_solid = self._join_annular_hollow(outer_wall, inner_wall, t)
            if fast_solid is not None:
                return fast_solid
        outer_brep = self._sweep_closed_profile(rail, [c_out], t, cap_planar=True)
        inner_brep = self._sweep_closed_profile(rail, [c_in], t, cap_planar=True)
        if outer_brep is None or inner_brep is None:
            return None
        diff = rg.Brep.CreateBooleanDifference(outer_brep, inner_brep, t)
        if diff and len(diff) > 0:
            return diff[0]
        return outer_brep

    def decode_brep(self, brep):
        if brep is None:
            return None
        bb = brep.GetBoundingBox(True)
        c = bb.Center if bb.IsValid else rg.Point3d.Origin
        sz = bb.Diagonal if bb.IsValid else rg.Vector3d.Zero
        planar = []
        curved = []
        planar_areas = []
        for idx, face in enumerate(brep.Faces):
            is_pl = False
            try:
                is_pl = face.IsPlanar()
            except Exception:
                is_pl = False
            amp = rg.AreaMassProperties.Compute(face)
            area = amp.Area if amp is not None else 0.0
            if is_pl:
                planar.append(idx)
                planar_areas.append((area, idx))
            else:
                curved.append(idx)
        planar_areas.sort()
        end_caps = [pair[1] for pair in planar_areas[:2]] if len(planar_areas) >= 2 and curved else []
        far = max(abs(c.X), abs(c.Y), abs(c.Z)) > 10000.0
        return {
            'face_count': brep.Faces.Count,
            'is_solid': bool(brep.IsSolid),
            'planar_face_indices': planar,
            'curved_face_indices': curved,
            'end_cap_indices': end_caps,
            'bbox_size': [round(abs(bb.Max.X - bb.Min.X), 3), round(abs(bb.Max.Y - bb.Min.Y), 3), round(abs(bb.Max.Z - bb.Min.Z), 3)] if bb.IsValid else [0, 0, 0],
            'center': [round(c.X, 3), round(c.Y, 3), round(c.Z, 3)],
            'far_from_origin': far
        }

    def hollow_brep(self, brep, thickness, open_ends=True, remove_face_indices=None, tol=None):
        if brep is None or thickness <= 0:
            return None
        t = tol if tol is not None else max(doc.ModelAbsoluteTolerance, 1e-3)
        local_list, vec = self.to_origin([brep])
        if not local_list:
            return None
        local = local_list[0]
        if not isinstance(local, rg.Brep):
            return None
        if local.SolidOrientation == rg.BrepSolidOrientation.Inward:
            local.Flip()
        rm = list(remove_face_indices) if remove_face_indices is not None else []
        if open_ends and not rm:
            info = self.decode_brep(local)
            if info and info.get('end_cap_indices'):
                rm = info['end_cap_indices']
        res_brep = None
        try:
            rm_sys = System.Array[int](rm)
            shelled = rg.Brep.CreateShell(local, rm_sys, -abs(float(thickness)), t)
            if shelled and len(shelled) > 0:
                best = shelled[0] if len(shelled) == 1 else (rg.Brep.JoinBreps(shelled, t)[0] if rg.Brep.JoinBreps(shelled, t) else shelled[0])
                if best is not None and best.IsValid and (best.IsSolid or not open_ends):
                    res_brep = best
        except Exception:
            res_brep = None
        if res_brep is None:
            try:
                keep_faces = [local.Faces[i].DuplicateFace(False) for i in range(local.Faces.Count) if i not in rm]
                wall_parts = rg.Brep.JoinBreps(keep_faces, t) if keep_faces else None
                if wall_parts and len(wall_parts) > 0:
                    off_res = rg.Brep.CreateOffsetBrep(wall_parts[0], -abs(float(thickness)), True, False, t)
                    if off_res and len(off_res) > 0 and off_res[0] and len(off_res[0]) > 0:
                        cand = off_res[0][0]
                        if cand is not None and cand.IsValid and cand.IsSolid:
                            res_brep = cand
            except Exception:
                res_brep = None
        if res_brep is None or not res_brep.IsValid:
            return None
        if res_brep.SolidOrientation == rg.BrepSolidOrientation.Inward:
            res_brep.Flip()
        return self.from_origin([res_brep], vec)[0]

    def safe_replace(self, obj_or_id, new_brep):
        if new_brep is None or not new_brep.IsValid:
            return False
        obj = obj_or_id if isinstance(obj_or_id, Rhino.DocObjects.RhinoObject) else None
        if obj is None:
            try:
                g = obj_or_id if isinstance(obj_or_id, System.Guid) else System.Guid.Parse(str(obj_or_id))
                obj = doc.Objects.FindId(g)
            except Exception:
                obj = None
        if obj is None:
            return False
        return bool(doc.Objects.Replace(obj.Id, new_brep))

mh = _MantisHelpers()
";
        }
    }
}
