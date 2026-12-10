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

    def _unitize(self, v, fallback):
        vec = rg.Vector3d(v.X, v.Y, v.Z)
        if not vec.IsValid or vec.Length < 1e-9:
            return rg.Vector3d(fallback.X, fallback.Y, fallback.Z)
        vec.Unitize()
        return vec

    def extract_centerline(self, brep_or_mesh, sample_count=32):
        if brep_or_mesh is None:
            return None
        b = brep_or_mesh if isinstance(brep_or_mesh, rg.Brep) else (brep_or_mesh.ToBrep() if hasattr(brep_or_mesh, 'ToBrep') else None)
        if b is None:
            return None
        t = max(doc.ModelAbsoluteTolerance, 1e-3)
        n = max(8, int(sample_count))
        bb = b.GetBoundingBox(True)
        # 1) Try paired longest continuous edges (common for extruded / swept ribbon or snake Breps)
        best_mid = None
        edge_crvs = []
        try:
            raw_edges = [e.DuplicateCurve() for e in b.Edges if e is not None]
            joined = rg.Curve.JoinCurves(raw_edges, t * 4.0) if raw_edges else None
            if joined:
                edge_crvs = sorted(list(joined), key=lambda c: c.GetLength(), reverse=True)
        except Exception:
            edge_crvs = []
        if len(edge_crvs) >= 2:
            c0 = edge_crvs[0]
            c1 = None
            l0 = c0.GetLength()
            for cand in edge_crvs[1:]:
                if l0 > 1e-6 and cand.GetLength() >= l0 * 0.55:
                    c1 = cand
                    break
            if c1 is not None:
                try:
                    if c0.PointAtStart.DistanceTo(c1.PointAtStart) > c0.PointAtStart.DistanceTo(c1.PointAtEnd):
                        c1 = c1.DuplicateCurve()
                        c1.Reverse()
                    c0.Domain = rg.Interval(0.0, 1.0)
                    c1.Domain = rg.Interval(0.0, 1.0)
                    pts = []
                    for i in range(n + 1):
                        u = float(i) / float(n)
                        p = (c0.PointAt(u) + c1.PointAt(u)) * 0.5
                        pts.append(p)
                    if len(pts) >= 2:
                        best_mid = rg.Curve.CreateInterpolatedCurve(pts, 3)
                except Exception:
                    best_mid = None
        if best_mid is not None and best_mid.IsValid:
            return best_mid
        if len(edge_crvs) >= 1 and edge_crvs[0].IsValid:
            return edge_crvs[0]
        # 2) Fallback along primary bounding-box axis section centroids
        if bb.IsValid:
            dx = bb.Max.X - bb.Min.X
            dy = bb.Max.Y - bb.Min.Y
            dz = bb.Max.Z - bb.Min.Z
            pts = []
            if dx >= dy and dx >= dz:
                for i in range(n + 1):
                    x = bb.Min.X + (dx * i / float(n))
                    pl = rg.Plane(rg.Point3d(x, bb.Center.Y, bb.Center.Z), rg.Vector3d.XAxis)
                    rc, crvs, _pts = rg.Intersect.Intersection.BrepPlane(b, pl, t)
                    if rc and crvs and len(crvs) > 0:
                        amp = rg.AreaMassProperties.Compute(crvs)
                        if amp is not None:
                            pts.append(amp.Centroid)
            elif dy >= dx and dy >= dz:
                for i in range(n + 1):
                    y = bb.Min.Y + (dy * i / float(n))
                    pl = rg.Plane(rg.Point3d(bb.Center.X, y, bb.Center.Z), rg.Vector3d.YAxis)
                    rc, crvs, _pts = rg.Intersect.Intersection.BrepPlane(b, pl, t)
                    if rc and crvs and len(crvs) > 0:
                        amp = rg.AreaMassProperties.Compute(crvs)
                        if amp is not None:
                            pts.append(amp.Centroid)
            if len(pts) >= 2:
                return rg.Curve.CreateInterpolatedCurve(pts, 3)
        return None

    def frames_along(self, curve, count=None, spacing=None, surface=None, up_hint=None):
        if curve is None:
            return []
        total_len = curve.GetLength()
        if total_len <= 1e-6:
            return []
        if count is not None and int(count) >= 2:
            ts = list(curve.DivideByCount(int(count) - 1, True) or [])
        elif spacing is not None and float(spacing) > 1e-6:
            ts = list(curve.DivideByLength(float(spacing), True) or [])
        else:
            ts = list(curve.DivideByCount(10, True) or [])
        if not ts:
            ts = [curve.Domain.Min, curve.Domain.Max]
        hint = self._unitize(up_hint if up_hint is not None else rg.Vector3d.ZAxis, rg.Vector3d.ZAxis)
        frames = []
        # Parallel-transport (rotation-minimizing) reference frame so S-curves never flip
        t0 = self._unitize(curve.TangentAt(ts[0]), rg.Vector3d.XAxis)
        prev_z = rg.Vector3d(hint.X, hint.Y, hint.Z)
        if abs(rg.Vector3d.Multiply(prev_z, t0)) > 0.98:
            prev_z = rg.Vector3d.YAxis
        prev_z = self._unitize(prev_z - (rg.Vector3d.Multiply(prev_z, t0) * t0), rg.Vector3d.ZAxis)
        host_brep = surface if isinstance(surface, rg.Brep) else (surface.ToBrep() if surface is not None and hasattr(surface, 'ToBrep') else None)

        for idx, tval in enumerate(ts):
            pt = curve.PointAt(tval)
            tang = self._unitize(curve.TangentAt(tval), t0)
            if idx == 0:
                z_axis = prev_z
            else:
                z_proj = prev_z - (rg.Vector3d.Multiply(prev_z, tang) * tang)
                z_axis = self._unitize(z_proj, prev_z)
            prev_z = z_axis
            if host_brep is not None:
                try:
                    rc, cp, ci, u, v, nvec = host_brep.ClosestPoint(pt, 0.0)
                    if rc and nvec.IsValid and nvec.Length > 1e-6:
                        nvec.Unitize()
                        if nvec.Z < 0 and hint.Z > 0.5:
                            nvec = -nvec
                        pt = cp
                        z_axis = nvec
                        tang = self._unitize(tang - (rg.Vector3d.Multiply(tang, z_axis) * z_axis), tang)
                except Exception:
                    pass
            x_axis = self._unitize(tang, rg.Vector3d.XAxis)
            y_axis = self._unitize(rg.Vector3d.CrossProduct(z_axis, x_axis), rg.Vector3d.YAxis)
            z_axis = self._unitize(rg.Vector3d.CrossProduct(x_axis, y_axis), z_axis)
            sub_len = curve.GetLength(rg.Interval(curve.Domain.Min, tval)) if tval > curve.Domain.Min else 0.0
            frames.append({
                'index': idx,
                'origin': pt,
                'x_axis': x_axis,
                'y_axis': y_axis,
                'z_axis': z_axis,
                'tangent': x_axis,
                'normal': z_axis,
                'binormal': y_axis,
                't': float(tval),
                'arc_length_mm': round(float(sub_len), 3)
            })
        return frames

    def object_anchor(self, brep, mode='base'):
        if brep is None:
            return None
        b = brep if isinstance(brep, rg.Brep) else (brep.ToBrep() if hasattr(brep, 'ToBrep') else None)
        if b is None:
            return None
        bb = b.GetBoundingBox(True)
        if not bb.IsValid:
            return None
        m = str(mode or 'base').strip().lower()
        vmp = rg.VolumeMassProperties.Compute(b)
        cent = vmp.Centroid if vmp is not None else bb.Center
        if m in ('centroid', 'center'):
            anchor = cent
        elif m == 'top':
            anchor = rg.Point3d(bb.Center.X, bb.Center.Y, bb.Max.Z)
        else:
            anchor = rg.Point3d(bb.Center.X, bb.Center.Y, bb.Min.Z)
        offset = bb.Center - anchor
        return {
            'anchor_point': anchor,
            'centroid': cent,
            'bbox_center': bb.Center,
            'anchor_offset': offset,
            'dx': round(abs(bb.Max.X - bb.Min.X), 3),
            'dy': round(abs(bb.Max.Y - bb.Min.Y), 3),
            'dz': round(abs(bb.Max.Z - bb.Min.Z), 3)
        }

    def export_array_manifest(self, out_path, element_brep, frames, layer_name='Bridge::Array', category='Generic Model', anchor_mode='base', seat_depth_mm=0.0, sat_path=''):
        import json, os
        anc = self.object_anchor(element_brep, anchor_mode) if element_brep is not None else None
        dx = anc['dx'] if anc else 200.0
        dy = anc['dy'] if anc else 200.0
        dz = anc['dz'] if anc else 500.0
        off = anc['anchor_offset'] if anc else rg.Vector3d.Zero
        items = []
        for f in (frames or []):
            o = f['origin']
            xa, ya, za = f['x_axis'], f['y_axis'], f['z_axis']
            seat = float(seat_depth_mm or 0.0)
            placed_pt = o + za * (-seat)
            f_idx = int(f['index'])
            items.append({
                'rhinoGuid': 'frame_' + str(f_idx),
                'bimSyncId': 'array_' + str(f_idx),
                'layerFullPath': layer_name,
                'layerName': layer_name.split('::')[-1],
                'objectName': str(category) + '_' + str(f_idx + 1),
                'objectType': 'Brep',
                'geometryPrimitiveType': 'Repetitive',
                'isClosed': True,
                'repetitionSignature': 'ArrayElement_%dx%dx%d' % (int(round(dx)), int(round(dy)), int(round(dz))),
                'repetitionCount': len(frames),
                'dx': dx,
                'dy': dy,
                'dz': dz,
                'centroid': [round(placed_pt.X, 4), round(placed_pt.Y, 4), round(placed_pt.Z, 4)],
                'xAxis': [round(xa.X, 6), round(xa.Y, 6), round(xa.Z, 6)],
                'yAxis': [round(ya.X, 6), round(ya.Y, 6), round(ya.Z, 6)],
                'zAxis': [round(za.X, 6), round(za.Y, 6), round(za.Z, 6)],
                'anchorOffsetMm': [round(off.X, 4), round(off.Y, 4), round(off.Z, 4)],
                'seatDepthMm': seat,
                'hostSurfaceNormal': [round(za.X, 6), round(za.Y, 6), round(za.Z, 6)],
                'pathTangent': [round(xa.X, 6), round(xa.Y, 6), round(xa.Z, 6)],
                'stationT': f.get('t', 0.0),
                'stationArcLengthMm': f.get('arc_length_mm', 0.0),
                'satFilePath': sat_path or '',
                'userText': { 'BIM_Category': category, 'BIM_ArrayIndex': str(f['index']) }
            })
        payload = { 'sourceUnits': 'Millimeters', 'items': items }
        d = os.path.dirname(out_path)
        if d and not os.path.exists(d):
            os.makedirs(d)
        with open(out_path, 'w') as fp:
            json.dump(payload, fp, indent=2)
        return out_path

    def _ensure_layer(self, layer_path):
        if not layer_path:
            return doc.Layers.CurrentLayerIndex
        parts = [p.strip() for p in str(layer_path).split('::') if p.strip()]
        if not parts:
            return doc.Layers.CurrentLayerIndex
        parent_id = System.Guid.Empty
        cur_idx = doc.Layers.CurrentLayerIndex
        for part in parts:
            found_idx = -1
            for lyr in doc.Layers:
                if lyr is None or lyr.IsDeleted:
                    continue
                if lyr.Name == part and lyr.ParentLayerId == parent_id:
                    found_idx = lyr.Index
                    parent_id = lyr.Id
                    break
            if found_idx < 0:
                nl = Rhino.DocObjects.Layer()
                nl.Name = part
                if parent_id != System.Guid.Empty:
                    nl.ParentLayerId = parent_id
                found_idx = doc.Layers.Add(nl)
                if found_idx >= 0:
                    parent_id = doc.Layers[found_idx].Id
            if found_idx >= 0:
                cur_idx = found_idx
        return cur_idx

    def _parse_obj_fallback(self, file_path, unit_scale=1.0):
        mesh = rg.Mesh()
        verts = []
        with open(file_path, 'r') as fp:
            for raw in fp:
                line = raw.strip()
                if not line or line.startswith('#'):
                    continue
                parts = line.split()
                if not parts:
                    continue
                if parts[0] == 'v' and len(parts) >= 4:
                    x = float(parts[1]) * unit_scale
                    y = float(parts[2]) * unit_scale
                    z = float(parts[3]) * unit_scale
                    verts.append(mesh.Vertices.Add(x, y, z))
                elif parts[0] == 'f' and len(parts) >= 4:
                    fidx = []
                    for tok in parts[1:]:
                        v_str = tok.split('/')[0]
                        if not v_str:
                            continue
                        vi = int(v_str)
                        vi = (len(verts) + vi) if vi < 0 else (vi - 1)
                        if 0 <= vi < len(verts):
                            fidx.append(verts[vi])
                    if len(fidx) == 3:
                        mesh.Faces.AddFace(fidx[0], fidx[1], fidx[2])
                    elif len(fidx) == 4:
                        mesh.Faces.AddFace(fidx[0], fidx[1], fidx[2], fidx[3])
                    elif len(fidx) > 4:
                        for k in range(1, len(fidx) - 1):
                            mesh.Faces.AddFace(fidx[0], fidx[k], fidx[k + 1])
        if mesh.Vertices.Count == 0 or mesh.Faces.Count == 0:
            return None
        mesh.Normals.ComputeNormals()
        mesh.Compact()
        return mesh

    def import_file(self, file_path, layer_path=None, user_text=None):
        import os
        if not file_path or not os.path.exists(file_path):
            raise ValueError('Import file not found: ' + str(file_path))

        before_ids = set(o.Id for o in doc.Objects if o is not None and not o.IsDeleted)
        ext = os.path.splitext(file_path)[1].lower()

        if ext == '.3dm':
            f3dm = Rhino.FileIO.File3dm.Read(file_path)
            if f3dm is not None:
                for fo in f3dm.Objects:
                    if fo is not None and fo.Geometry is not None:
                        attr = fo.Attributes.Duplicate() if fo.Attributes is not None else Rhino.DocObjects.ObjectAttributes()
                        doc.Objects.Add(fo.Geometry, attr)
                f3dm.Dispose()
        elif ext == '.obj':
            imported_via_api = False
            try:
                ro = Rhino.FileIO.FileReadOptions()
                ro.ImportMode = True
                ro.BatchMode = True
                ro.ScaleGeometry = True
                fopt = Rhino.FileIO.FileObjReadOptions(ro)
                fopt.IgnoreTextures = True
                imported_via_api = bool(Rhino.FileIO.FileObj.Read(file_path, doc, fopt))
            except Exception:
                imported_via_api = False

            new_check = [o for o in doc.Objects if o is not None and not o.IsDeleted and o.Id not in before_ids]
            if not imported_via_api or len(new_check) == 0:
                mm_scale = Rhino.RhinoMath.UnitScale(Rhino.UnitSystem.Millimeters, doc.ModelUnitSystem)
                mesh = self._parse_obj_fallback(file_path, mm_scale)
                if mesh is not None:
                    doc.Objects.AddMesh(mesh)
        else:
            ro = Rhino.FileIO.FileReadOptions()
            ro.ImportMode = True
            ro.BatchMode = True
            ro.ScaleGeometry = True
            ok = Rhino.RhinoDoc.ReadFile(file_path, ro)
            if not ok:
                raise RuntimeError('RhinoDoc.ReadFile could not import: ' + str(file_path))

        new_objs = [o for o in doc.Objects if o is not None and not o.IsDeleted and o.Id not in before_ids]
        lyr_idx = self._ensure_layer(layer_path) if layer_path else -1
        out_guids = []
        for o in new_objs:
            changed = False
            if lyr_idx >= 0 and o.Attributes.LayerIndex != lyr_idx:
                o.Attributes.LayerIndex = lyr_idx
                changed = True
            if user_text:
                for k, v in user_text.items():
                    if k and v is not None:
                        o.Attributes.SetUserString(str(k), str(v))
                        changed = True
            if changed:
                o.CommitChanges()
            out_guids.append(str(o.Id))
        return out_guids

    def import_bridge_manifest(self, manifest_path, default_layer='Revit_Bridge'):
        import json, os
        if not manifest_path or not os.path.exists(manifest_path):
            raise ValueError('Manifest not found: ' + str(manifest_path))

        with open(manifest_path, 'r') as fp:
            mf = json.load(fp)

        base_dir = os.path.dirname(manifest_path)
        items = mf.get('items') or []
        seen_files = set()
        imported_guids = []
        per_file_counts = {}
        errors = []
        overall_bb = rg.BoundingBox.Unset

        def _resolve_path(it):
            for key in ('satFilePath', 'objFilePath', 'filePath', 'artifactPath'):
                cand = it.get(key)
                if cand:
                    full = cand if os.path.isabs(cand) else os.path.join(base_dir, cand)
                    if os.path.exists(full):
                        return full
            eid = it.get('bimRevitElementId') or it.get('revitElementId') or it.get('elementId') or it.get('bimSyncId')
            if eid:
                for ext in ('.sat', '.obj', '.3dm'):
                    c1 = os.path.join(base_dir, 'elem_' + str(eid) + ext)
                    if os.path.exists(c1):
                        return c1
            return None

        for it in items:
            fpath = _resolve_path(it)
            if not fpath:
                continue
            norm = os.path.normcase(os.path.abspath(fpath))
            if norm in seen_files:
                continue
            seen_files.add(norm)

            cat = it.get('bimCategory') or it.get('category') or 'Elements'
            layer = it.get('layerFullPath') or (default_layer + '::' + str(cat))
            ut = {}
            raw_ut = it.get('userText')
            if isinstance(raw_ut, dict):
                for uk, uv in raw_ut.items():
                    if uk and uv is not None:
                        ut[str(uk)] = str(uv)
            for mk, uk in (('bimSyncId', 'BIM_SyncId'), ('bimRevitElementId', 'BIM_RevitElementId'), ('bimRevitUniqueId', 'BIM_RevitUniqueId'), ('bimCategory', 'BIM_Category'), ('bimLevel', 'BIM_Level'), ('bimFamily', 'BIM_Family'), ('bimType', 'BIM_Type'), ('objectName', 'BIM_Name')):
                val = it.get(mk)
                if val is not None and str(val).strip():
                    ut[uk] = str(val)

            try:
                guids = self.import_file(fpath, layer, ut)
                per_file_counts[os.path.basename(fpath)] = len(guids)
                for g_str in guids:
                    imported_guids.append(g_str)
                    ro = doc.Objects.FindId(System.Guid.Parse(g_str))
                    if ro is not None and ro.Geometry is not None:
                        bb = ro.Geometry.GetBoundingBox(True)
                        if bb.IsValid:
                            overall_bb = rg.BoundingBox.Union(overall_bb, bb) if overall_bb.IsValid else bb
            except Exception as ex:
                errors.append(os.path.basename(fpath) + ': ' + str(ex))

        # Import any 2D/3D curves embedded in manifest items (Detail Items, Lines, Annotations, ModelCurves)
        mm_scale = Rhino.RhinoMath.UnitScale(Rhino.UnitSystem.Millimeters, doc.ModelUnitSystem)
        curve_count = 0
        for it in items:
            raw_curves = it.get('curves')
            if not raw_curves:
                continue
            cat = it.get('bimCategory') or it.get('category') or 'Curves'
            layer = it.get('layerFullPath') or (default_layer + '::' + str(cat))
            lyr_idx = self._ensure_layer(layer)
            ut = {}
            for mk, uk in (('bimSyncId', 'BIM_SyncId'), ('bimRevitElementId', 'BIM_RevitElementId'), ('bimRevitUniqueId', 'BIM_RevitUniqueId'), ('bimCategory', 'BIM_Category'), ('bimLevel', 'BIM_Level'), ('bimFamily', 'BIM_Family'), ('bimType', 'BIM_Type'), ('objectName', 'BIM_Name')):
                val = it.get(mk)
                if val is not None and str(val).strip():
                    ut[uk] = str(val)
            for pts in raw_curves:
                if not pts or len(pts) < 2:
                    continue
                try:
                    rh_pts = [rg.Point3d(float(p[0]) * mm_scale, float(p[1]) * mm_scale, float(p[2]) * mm_scale) for p in pts]
                    plc = rg.PolylineCurve(rh_pts)
                    if plc is not None and plc.IsValid:
                        gid = doc.Objects.AddCurve(plc)
                        if gid != System.Guid.Empty:
                            ro = doc.Objects.FindId(gid)
                            if ro is not None:
                                if lyr_idx >= 0:
                                    ro.Attributes.LayerIndex = lyr_idx
                                for uk, uv in ut.items():
                                    ro.Attributes.SetUserString(uk, uv)
                                ro.CommitChanges()
                                bb = ro.Geometry.GetBoundingBox(True)
                                if bb.IsValid:
                                    overall_bb = rg.BoundingBox.Union(overall_bb, bb) if overall_bb.IsValid else bb
                            imported_guids.append(str(gid))
                            curve_count += 1
                except Exception as cex:
                    errors.append('curve: ' + str(cex))

        doc.Views.Redraw()
        return {
            'importedCount': len(imported_guids),
            'importedGuids': imported_guids,
            'perFileCounts': per_file_counts,
            'importedCurveCount': curve_count,
            'boundsMin': [round(overall_bb.Min.X, 2), round(overall_bb.Min.Y, 2), round(overall_bb.Min.Z, 2)] if overall_bb.IsValid else None,
            'boundsMax': [round(overall_bb.Max.X, 2), round(overall_bb.Max.Y, 2), round(overall_bb.Max.Z, 2)] if overall_bb.IsValid else None,
            'errors': errors
        }

mh = _MantisHelpers()
";
        }
    }
}
