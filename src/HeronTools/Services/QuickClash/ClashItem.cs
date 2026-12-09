// Heron-Agent:  none
// Heron-Step:   1
// Heron-Status: DRAFT
// Heron-Since:  1.0.0
// Heron-Layer:  revit
// See docs/metadata-standard.md

// Quick Clash - one element taking part in a test: its box (always), its solids (read only when a box overlap
// asks for them) and the MEP elements it is connected to. Everything is in this model's coordinates.
//
// Meshes (linked models only): a linked IFC object that Revit could not rebuild as a solid comes in as a mesh - a
// skin of triangles with no inside, which Revit cannot cut against a duct. Each mesh is closed into a solid in memory
// (nothing is added to the model) and tested like any other solid. If an element has no solid at all and a mesh
// will not close (open, damaged or very detailed), that mesh's box is tested: a clash with it is Approximate.
// This model's own elements are read as before (solids only).

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using HeronTools.Utils;

namespace HeronTools.Services.QuickClash
{
    internal sealed class ClashItem
    {
        private static readonly Options GeometryOptions = new Options
        {
            DetailLevel = ViewDetailLevel.Fine,
            ComputeReferences = false,
            IncludeNonVisibleObjects = false
        };

        /// <summary>
        /// A mesh with more triangles than this is not closed into a solid (it would hold the run up): only its box is
        /// used. Pipes, beams and equipment from an IFC file stay far below it.
        /// </summary>
        internal const int MaxMeshTriangles = 10000;

        private List<SolidPart> _solids;
        private List<SolidPart> _meshBoxes;
        private int _solidsFromMeshes;
        private HashSet<long> _connected;

        private ClashItem(Element element, Transform toHost, long linkInstanceId, XYZ min, XYZ max)
        {
            Element = element;
            ToHost = toHost;
            LinkInstanceId = linkInstanceId;
            Id = element.Id.LongValue();
            Min = min;
            Max = max;
        }

        public Element Element { get; }
        public long Id { get; }

        /// <summary>-1 for this model.</summary>
        public long LinkInstanceId { get; }

        /// <summary>Null for this model; the link's total transform otherwise.</summary>
        public Transform ToHost { get; }

        public XYZ Min { get; }
        public XYZ Max { get; }

        /// <summary>The element's box in this model's coordinates, or null when it has no box (nothing to test).</summary>
        public static ClashItem Create(Element element, Transform toHost, long linkInstanceId)
        {
            BoundingBoxXYZ box = element.get_BoundingBox(null);
            if (box == null || !box.Enabled)
                return null;

            Transform t = box.Transform ?? Transform.Identity;
            if (toHost != null)
                t = toHost.Multiply(t);

            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            foreach (double x in new[] { box.Min.X, box.Max.X })
            foreach (double y in new[] { box.Min.Y, box.Max.Y })
            foreach (double z in new[] { box.Min.Z, box.Max.Z })
            {
                XYZ p = t.OfPoint(new XYZ(x, y, z));
                minX = Math.Min(minX, p.X); minY = Math.Min(minY, p.Y); minZ = Math.Min(minZ, p.Z);
                maxX = Math.Max(maxX, p.X); maxY = Math.Max(maxY, p.Y); maxZ = Math.Max(maxZ, p.Z);
            }
            return new ClashItem(element, toHost, linkInstanceId, new XYZ(minX, minY, minZ), new XYZ(maxX, maxY, maxZ));
        }

        /// <summary>The element's solids with volume, in this model's coordinates, each with its box. Read once, then kept.</summary>
        public List<SolidPart> Solids
        {
            get
            {
                ReadShapes();
                return _solids;
            }
        }

        /// <summary>
        /// The boxes of the element's meshes that could not be closed into a solid, in this model's coordinates.
        /// Only these boxes can be tested, so a clash found with one is Approximate.
        /// </summary>
        public List<SolidPart> MeshBoxes
        {
            get
            {
                ReadShapes();
                return _meshBoxes;
            }
        }

        /// <summary>How many of <see cref="Solids"/> were closed from meshes (an IFC object, usually).</summary>
        public int SolidsFromMeshes
        {
            get
            {
                ReadShapes();
                return _solidsFromMeshes;
            }
        }

        /// <summary>True when nothing of the element can be tested: no solid, no mesh (a family of lines only).</summary>
        public bool HasNoShape => Solids.Count == 0 && MeshBoxes.Count == 0;

        /// <summary>The shapes the overlay draws for this element: its solids, and a box for each mesh only boxed.</summary>
        public List<Solid> OverlaySolids()
        {
            var shapes = Solids.Select(p => p.Solid).ToList();
            foreach (SolidPart box in MeshBoxes)
            {
                Solid boxSolid = BoxSolid(box.Min, box.Max);
                if (boxSolid != null)
                    shapes.Add(boxSolid);
            }
            return shapes;
        }

        /// <summary>Reads the element's solids and meshes once, then keeps them.</summary>
        private void ReadShapes()
        {
            if (_solids != null)
                return;
            var rawSolids = new List<Solid>();
            var rawMeshes = new List<Mesh>();
            try
            {
                Collect(Element.get_Geometry(GeometryOptions), rawSolids, rawMeshes);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // An element Revit cannot give geometry for is simply not tested.
            }

            _solids = new List<SolidPart>(rawSolids.Count);
            _meshBoxes = new List<SolidPart>();
            foreach (Solid solid in rawSolids)
                AddSolid(solid, fromMesh: false);

            // Meshes only of a linked model's elements (an IFC link): this model's own families and topography are
            // tested exactly as before. Topography is a mesh by nature - its box would "clash" with everything on site.
            if (LinkInstanceId < 0 || IsTopography(Element))
                return;

            var unclosed = new List<SolidPart>();
            foreach (Mesh mesh in rawMeshes)
            {
                List<Solid> closed = mesh.NumTriangles <= MaxMeshTriangles ? SolidsFromMesh(mesh) : null;
                int before = _solids.Count;
                if (closed != null)
                    foreach (Solid solid in closed)
                        AddSolid(solid, fromMesh: true);
                if (_solids.Count == before)
                {
                    SolidPart box = MeshBox(mesh);
                    if (box != null)
                        unclosed.Add(box);
                }
            }

            // A box is only a stand-in for an element with no solid at all. An element with real solids and one stray
            // open mesh (a detail line drawn as a mesh) is tested by its solids alone, as it was before.
            if (_solids.Count == 0)
                _meshBoxes.AddRange(unclosed);
        }

        private static bool IsTopography(Element element)
        {
            long category = element.Category?.Id.LongValue() ?? 0;
            return category == (long)(int)BuiltInCategory.OST_Topography;
        }

        private void AddSolid(Solid solid, bool fromMesh)
        {
            try
            {
                Solid placed = ToHost != null ? SolidUtils.CreateTransformed(solid, ToHost) : solid;
                _solids.Add(SolidPart.Create(placed));
                if (fromMesh)
                    _solidsFromMeshes++;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // a solid Revit cannot move is left out; the element's other solids are still tested
            }
        }

        /// <summary>
        /// The mesh closed into solids, in memory only, or null when it does not close (open, or damaged).
        /// Never a half result: Revit is asked for a true solid or nothing.
        /// </summary>
        private static List<Solid> SolidsFromMesh(Mesh mesh)
        {
            try
            {
                var builder = new TessellatedShapeBuilder
                {
                    Target = TessellatedShapeBuilderTarget.Solid,
                    Fallback = TessellatedShapeBuilderFallback.Abort,
                    GraphicsStyleId = ElementId.InvalidElementId
                };
                builder.OpenConnectedFaceSet(true);
                int faces = 0;
                for (int i = 0; i < mesh.NumTriangles; i++)
                {
                    MeshTriangle t = mesh.get_Triangle(i);
                    XYZ p0 = t.get_Vertex(0), p1 = t.get_Vertex(1), p2 = t.get_Vertex(2);
                    if ((p1 - p0).CrossProduct(p2 - p0).GetLength() < 1e-9)
                        continue;                       // a triangle with no area (all three points in a line)
                    builder.AddFace(new TessellatedFace(new List<XYZ> { p0, p1, p2 }, ElementId.InvalidElementId));
                    faces++;
                }
                builder.CloseConnectedFaceSet();
                if (faces < 4)
                    return null;                        // fewer than 4 faces cannot enclose anything
                builder.Build();
                TessellatedShapeBuilderResult result = builder.GetBuildResult();
                if (result == null || result.Outcome != TessellatedShapeBuilderOutcome.Solid)
                    return null;
                List<Solid> solids = result.GetGeometricalObjects()
                    .OfType<Solid>()
                    .Where(s => s.Faces.Size > 0 && s.Volume > 1e-9)
                    .ToList();
                return solids.Count > 0 ? solids : null;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;                            // Revit refused the mesh: its box is used instead
            }
        }

        /// <summary>The mesh's box in this model's coordinates, or null for a mesh with no points.</summary>
        private SolidPart MeshBox(Mesh mesh)
        {
            IList<XYZ> points = mesh.Vertices;
            if (points == null || points.Count == 0)
                return null;
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            foreach (XYZ raw in points)
            {
                XYZ p = ToHost != null ? ToHost.OfPoint(raw) : raw;
                minX = Math.Min(minX, p.X); minY = Math.Min(minY, p.Y); minZ = Math.Min(minZ, p.Z);
                maxX = Math.Max(maxX, p.X); maxY = Math.Max(maxY, p.Y); maxZ = Math.Max(maxZ, p.Z);
            }
            return SolidPart.BoxOnly(new XYZ(minX, minY, minZ), new XYZ(maxX, maxY, maxZ));
        }

        /// <summary>A box-shaped solid for the overlay (at least 1 mm thick each way), or null if Revit refuses it.</summary>
        private static Solid BoxSolid(XYZ min, XYZ max)
        {
            const double least = Constants.MM_TO_FEET;
            double x0 = min.X, y0 = min.Y, z0 = min.Z;
            double x1 = Math.Max(max.X, x0 + least), y1 = Math.Max(max.Y, y0 + least), z1 = Math.Max(max.Z, z0 + least);
            try
            {
                var a = new XYZ(x0, y0, z0); var b = new XYZ(x1, y0, z0);
                var c = new XYZ(x1, y1, z0); var d = new XYZ(x0, y1, z0);
                var loop = CurveLoop.Create(new List<Curve>
                {
                    Line.CreateBound(a, b), Line.CreateBound(b, c), Line.CreateBound(c, d), Line.CreateBound(d, a)
                });
                return GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { loop }, XYZ.BasisZ, z1 - z0);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;                            // the clash is still listed; only its overlay box is missing
            }
        }

        /// <summary>Ids of the elements joined to this one through MEP connectors (same model only).</summary>
        public HashSet<long> ConnectedIds
        {
            get
            {
                if (_connected != null)
                    return _connected;
                _connected = new HashSet<long>();

                // Insulation and lining sit around their own duct or pipe - always "clashing" with it.
                if (Element is InsulationLiningBase wrap && wrap.HostElementId != null)
                    _connected.Add(wrap.HostElementId.LongValue());

                ConnectorManager manager = null;
                if (Element is MEPCurve curve)
                    manager = curve.ConnectorManager;
                else if (Element is FamilyInstance fi && fi.MEPModel != null)
                    manager = fi.MEPModel.ConnectorManager;
                if (manager == null)
                    return _connected;

                try
                {
                    foreach (Connector connector in manager.Connectors)
                    {
                        if (!connector.IsConnected)
                            continue;
                        foreach (Connector other in connector.AllRefs)
                        {
                            if (other?.Owner != null && other.Owner.Id.LongValue() != Id)
                                _connected.Add(other.Owner.Id.LongValue());
                        }
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // Some families report connectors they cannot list; they are then simply not skipped.
                }
                return _connected;
            }
        }

        private static void Collect(GeometryElement geometry, List<Solid> solids, List<Mesh> meshes)
        {
            if (geometry == null)
                return;
            foreach (GeometryObject obj in geometry)
            {
                if (obj is Solid solid)
                {
                    if (solid.Faces.Size > 0 && solid.Volume > 1e-9)
                        solids.Add(solid);
                }
                else if (obj is Mesh mesh)
                {
                    if (mesh.NumTriangles > 0)
                        meshes.Add(mesh);
                }
                else if (obj is GeometryInstance instance)
                {
                    Collect(instance.GetInstanceGeometry(), solids, meshes);
                }
            }
        }
    }

    /// <summary>
    /// One solid of an element and its box, both in this model's coordinates - or, for a mesh that could not be
    /// closed, the box alone (<see cref="Solid"/> is null then).
    /// </summary>
    internal sealed class SolidPart
    {
        private SolidPart(Solid solid, XYZ min, XYZ max) { Solid = solid; Min = min; Max = max; }

        /// <summary>A box with no solid: the part of a mesh that could not be closed.</summary>
        public static SolidPart BoxOnly(XYZ min, XYZ max) => new SolidPart(null, min, max);

        public Solid Solid { get; }
        public XYZ Min { get; }
        public XYZ Max { get; }

        public static SolidPart Create(Solid solid)
        {
            BoundingBoxXYZ box = solid.GetBoundingBox();
            Transform t = box.Transform ?? Transform.Identity;
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            foreach (double x in new[] { box.Min.X, box.Max.X })
            foreach (double y in new[] { box.Min.Y, box.Max.Y })
            foreach (double z in new[] { box.Min.Z, box.Max.Z })
            {
                XYZ p = t.OfPoint(new XYZ(x, y, z));
                minX = Math.Min(minX, p.X); minY = Math.Min(minY, p.Y); minZ = Math.Min(minZ, p.Z);
                maxX = Math.Max(maxX, p.X); maxY = Math.Max(maxY, p.Y); maxZ = Math.Max(maxZ, p.Z);
            }
            return new SolidPart(solid, new XYZ(minX, minY, minZ), new XYZ(maxX, maxY, maxZ));
        }
    }
}
