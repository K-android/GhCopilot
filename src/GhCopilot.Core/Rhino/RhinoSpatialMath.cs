using System;
using System.Collections.Generic;
using System.Linq;

namespace GhCopilot.Core.Rhino
{
    /// <summary>
    /// Pure, RhinoCommon-free 3D bounding-box spatial relationship utilities used by Mantis's
    /// live selection & nearby-object inspector (unit-testable without a live RhinoDoc).
    /// </summary>
    public static class RhinoSpatialMath
    {
        public readonly struct Box3
        {
            public Box3(double minX, double minY, double minZ, double maxX, double maxY, double maxZ)
            {
                MinX = Math.Min(minX, maxX);
                MinY = Math.Min(minY, maxY);
                MinZ = Math.Min(minZ, maxZ);
                MaxX = Math.Max(minX, maxX);
                MaxY = Math.Max(minY, maxY);
                MaxZ = Math.Max(minZ, maxZ);
            }

            public double MinX { get; }
            public double MinY { get; }
            public double MinZ { get; }
            public double MaxX { get; }
            public double MaxY { get; }
            public double MaxZ { get; }

            public double SizeX => MaxX - MinX;
            public double SizeY => MaxY - MinY;
            public double SizeZ => MaxZ - MinZ;

            public Box3 Inflate(double margin)
            {
                double m = Math.Max(0.0, margin);
                return new Box3(MinX - m, MinY - m, MinZ - m, MaxX + m, MaxY + m, MaxZ + m);
            }

            public bool Intersects(Box3 other, double tolerance = 1e-6)
            {
                double tol = Math.Max(0.0, tolerance);
                return MinX <= other.MaxX + tol && MaxX + tol >= other.MinX
                    && MinY <= other.MaxY + tol && MaxY + tol >= other.MinY
                    && MinZ <= other.MaxZ + tol && MaxZ + tol >= other.MinZ;
            }

            public bool IntersectsXY(Box3 other, double tolerance = 1e-6)
            {
                double tol = Math.Max(0.0, tolerance);
                return MinX <= other.MaxX + tol && MaxX + tol >= other.MinX
                    && MinY <= other.MaxY + tol && MaxY + tol >= other.MinY;
            }
        }

        /// <summary>
        /// Classifies how a candidate object's bounding box relates spatially to a reference selection box
        /// (e.g., walls protruding above or outside a selected roof).
        /// </summary>
        public static List<string> ClassifySpatialRelations(Box3 selectionBox, Box3 candidateBox, double tolerance = 1e-3)
        {
            double tol = Math.Max(1e-6, tolerance);
            var relations = new List<string>();

            bool overlaps3D = selectionBox.Intersects(candidateBox, tol);
            bool overlapsXY = selectionBox.IntersectsXY(candidateBox, tol);

            if (overlaps3D)
            {
                relations.Add("intersects_selection_bbox");
            }
            if (overlapsXY)
            {
                relations.Add("overlaps_selection_xy");
            }

            bool extendsAboveZ = candidateBox.MaxZ > selectionBox.MaxZ + tol;
            bool extendsBelowZ = candidateBox.MinZ < selectionBox.MinZ - tol;
            bool extendsOutsideXY =
                candidateBox.MinX < selectionBox.MinX - tol ||
                candidateBox.MaxX > selectionBox.MaxX + tol ||
                candidateBox.MinY < selectionBox.MinY - tol ||
                candidateBox.MaxY > selectionBox.MaxY + tol;

            if (extendsAboveZ)
            {
                relations.Add("extends_above_selection_z");
            }
            if (extendsBelowZ)
            {
                relations.Add("extends_below_selection_z");
            }
            if (extendsOutsideXY && overlapsXY)
            {
                relations.Add("extends_outside_selection_xy");
            }

            bool containedInside =
                candidateBox.MinX >= selectionBox.MinX - tol &&
                candidateBox.MaxX <= selectionBox.MaxX + tol &&
                candidateBox.MinY >= selectionBox.MinY - tol &&
                candidateBox.MaxY <= selectionBox.MaxY + tol &&
                candidateBox.MinZ >= selectionBox.MinZ - tol &&
                candidateBox.MaxZ <= selectionBox.MaxZ + tol;

            if (containedInside)
            {
                relations.Add("contained_in_selection_bbox");
            }

            if (relations.Count == 0)
            {
                relations.Add("nearby");
            }

            return relations;
        }
    }
}
