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
        outer_brep = self._sweep_closed_profile(rail, [outer_crv], t, cap_planar=True)
        inner_brep = self._sweep_closed_profile(rail, [inner_crv], t, cap_planar=True)
        if outer_brep is None or inner_brep is None:
            return None
        inner_brep.Flip()
        if rail.IsClosed:
            joined = rg.Brep.JoinBreps([outer_brep, inner_brep], t)
            if joined and len(joined) == 1:
                if not joined[0].IsSolid:
                    joined[0].Flip()
                return joined[0]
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
        outer_brep = self._sweep_closed_profile(rail, [c_out], t, cap_planar=True)
        inner_brep = self._sweep_closed_profile(rail, [c_in], t, cap_planar=True)
        if outer_brep is None or inner_brep is None:
            return None
        inner_brep.Flip()
        if rail.IsClosed:
            joined = rg.Brep.JoinBreps([outer_brep, inner_brep], t)
            if joined and len(joined) == 1:
                if not joined[0].IsSolid:
                    joined[0].Flip()
                return joined[0]
        diff = rg.Brep.CreateBooleanDifference(outer_brep, inner_brep, t)
        if diff and len(diff) > 0:
            return diff[0]
        return outer_brep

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
