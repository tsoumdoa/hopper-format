using System;
using System.Collections.Generic;
using System.Drawing;
using Grasshopper.Kernel;
using HopperFormat.Layout;

namespace HopperFormat
{
    internal static class BackwardWireCapture
    {
        // Measure before Apply, using final composed pivots for every action. Walking
        // input Sources once counts parallel wires separately without double counting
        // wires between two target objects (including different format-all roots).
        // Target membership is independent of movement, including successful no-ops.
        internal static BackwardWireCounts Count(IReadOnlyList<WireX> wires, IReadOnlyList<Move> moves,
            IReadOnlyDictionary<Guid, IGH_DocumentObject> objects, IReadOnlyDictionary<Guid, Size> panelSizes = null)
        {
            var dx = new Dictionary<Guid, double>(moves.Count);
            for (int i = 0; i < moves.Count; i++)
            {
                var m = moves[i];
                dx[m.Id] = m.Pivot.X - objects[m.Id].Attributes.Pivot.X;
            }
            var relevant = new List<WireX>(wires.Count);
            for (int i = 0; i < wires.Count; i++)
            {
                var w = wires[i];
                if (objects.ContainsKey(w.From) || objects.ContainsKey(w.To)) relevant.Add(w);
            }
            Dictionary<Guid, double> widthChanges = null;
            if (panelSizes?.Count > 0)
            {
                widthChanges = new Dictionary<Guid, double>(panelSizes.Count);
                foreach (var (id, size) in panelSizes)
                    widthChanges[id] = size.Width - objects[id].Attributes.Bounds.Width;
            }
            return BackwardWires.Count(relevant, dx, widthChanges);
        }

        // Capture connectivity even when grip geometry is unknown: satellite
        // eligibility is about all physical wires, not just measurable grips.
        internal static IReadOnlyList<WireX> Capture(GH_Document document)
        {
            var owners = new Dictionary<IGH_Param, Guid>();
            var inputs = new List<IGH_Param>();
            var docObjects = document.Objects;
            for (int i = 0; i < docObjects.Count; i++)
            {
                var obj = docObjects[i];
                if (obj is IGH_Component component)
                {
                    var id = obj.InstanceGuid;
                    var compIn = component.Params.Input;
                    for (int p = 0; p < compIn.Count; p++)
                    {
                        var port = compIn[p];
                        owners[port] = id;
                        inputs.Add(port);
                    }
                    var compOut = component.Params.Output;
                    for (int p = 0; p < compOut.Count; p++)
                        owners[compOut[p]] = id;
                }
                else if (obj is IGH_Param param && param.Kind == GH_ParamKind.floating)
                { owners[param] = obj.InstanceGuid; inputs.Add(param); }
            }
            var wires = new List<WireX>();
            for (int i = 0; i < inputs.Count; i++)
            {
                var input = inputs[i];
                var sources = input.Sources;
                if (sources.Count == 0) continue;
                if (!owners.TryGetValue(input, out var to)) continue;
                double inX = input.Attributes?.InputGrip.X ?? double.NaN;
                for (int s = 0; s < sources.Count; s++)
                {
                    var source = sources[s];
                    if (!owners.TryGetValue(source, out var from)) continue;
                    wires.Add(new WireX(from, source.Attributes?.OutputGrip.X ?? double.NaN, to, inX));
                }
            }
            return wires;
        }
    }
}
