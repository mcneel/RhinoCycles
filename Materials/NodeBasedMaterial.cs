/**
Copyright 2026 Robert McNeel and Associates

Licensed under the Apache License, Version 2.0 (the "License");
you may not use this file except in compliance with the License.
You may obtain a copy of the License at

http://www.apache.org/licenses/LICENSE-2.0

Unless required by applicable law or agreed to in writing, software
distributed under the License is distributed on an "AS IS" BASIS,
WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
See the License for the specific language governing permissions and
limitations under the License.
**/

using ccl.ShaderNodes.Sockets;
using Rhino.DocObjects;
using Rhino.Render;
using Rhino.UI;
using RhinoCyclesCore.Core;
using RhinoCyclesCore.Settings;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using StdCS = Rhino.Render.RenderMaterial.StandardChildSlots;

namespace RhinoCyclesCore.Materials
{
	/// <summary>
	/// A Cycles shader graph in Cycles' own XML, as the Grasshopper 2 Cycles components write it.
	/// Any node type Cycles has can be used, as the graph is built by ccycles, not csycles.
	/// </summary>
	[Guid("E5B2C7F2-C65B-44DB-923E-A3EB96EE60DC")]
	[CustomRenderContent(IsElevated = true)]
	public class NodeBasedMaterial : RenderMaterial, ICyclesMaterial
	{
		/* Field names are shared with the Grasshopper 2 Cycles components, which set them by name. */
		public const string GraphXmlField = "cycles-graph-xml";
		private const string GraphXmlPrompt = "Cycles XML";
		public const string SourceField = "cycles-graph-source";
		/* The Grasshopper 2 document the graph came from, for editing it again. Base64 text, as RDK
		 * undo cannot restore a byte array field. */
		public const string DocumentField = "cycles-graph-gh2-document";
		/* Values the material editor changed in the XML that the document does not have yet. */
		public const string EditsField = "cycles-graph-edits";

		/* While the graph is empty, the Principled BSDF a new graph starts with in Grasshopper 2. */
		internal const string EmptyGraphXml = "<principled_bsdf name=\"principled_bsdf\" />" +
		                                     "<connect from=\"principled_bsdf BSDF\" to=\"output surface\" />";

		private static readonly Dictionary<Size, Bitmap> material_icons = new Dictionary<Size, Bitmap>();

		private string _graphXml = string.Empty;

		/* Set while this class changes the graph itself, which is not a replacement. */
		[ThreadStatic]
		private static bool g_changing;

		static NodeBasedMaterial()
		{
			RenderContent.ContentFieldChanged += OnContentFieldChanged;
			RenderContent.ContentChanged += OnContentChanged;
		}

		/* The graph a change in the UI replaced, and the one it set, by material id. Only the UI
		 * thread reads and writes it. */
		private static readonly Dictionary<Guid, (string Before, string After)> g_uiGraphChanges = new Dictionary<Guid, (string Before, string After)>();

		/// <summary>
		/// Note the graph a change in the UI replaced, which a replacement of the graph puts back
		/// before its own undo step, so one undo goes back to the material as it was.
		/// </summary>
		private static void OnContentChanged(object sender, RenderContentChangedEventArgs e)
		{
			// An undo or redo of the graph while it is open in Grasshopper 2 opens it again from the material.
			if (!g_changing && e.ChangeContext == ChangeContexts.Undo && e.Content is NodeBasedMaterial undone)
			{
				var undoneId = undone.Id;
				Eto.Forms.Application.Instance.AsyncInvoke(() => ReloadInGrasshopper(undoneId));
				return;
			}

			if (g_changing || e.ChangeContext != ChangeContexts.UI || !(e.Content is NodeBasedMaterial changed) || e.OldContent == null)
				return;

			if (e.OldContent.Fields.TryGetValue(GraphXmlField, out string before) &&
			    changed.Fields.TryGetValue(GraphXmlField, out string after) && before != after)
				g_uiGraphChanges[changed.Id] = (before, after);
		}

		/// <summary>
		/// XML typed or pasted into the Cycles XML field replaces the graph. Grasshopper 2 writes
		/// the field in the Program context, and the material's own changes are flagged.
		/// </summary>
		private static void OnContentFieldChanged(object sender, RenderContentFieldChangedEventArgs e)
		{
			// RDK names the field by its prompt here.
			var field = e.FieldName;
			if (g_changing || e.ChangeContext != ChangeContexts.UI || (field != GraphXmlField && field != GraphXmlPrompt) || !(e.Content is NodeBasedMaterial changed))
				return;

			// Not while the content is in the middle of changing.
			var id = changed.Id;
			var doc = changed.DocumentAssoc;
			Eto.Forms.Application.Instance.AsyncInvoke(() =>
			{
				if (!(FindInDocument(doc, id) is NodeBasedMaterial material) ||
				    !material.Fields.TryGetValue(GraphXmlField, out string text))
					return;

				// The graph before this change, if the change noted is this one.
				string previous = null;
				if (g_uiGraphChanges.TryGetValue(id, out var change))
				{
					g_uiGraphChanges.Remove(id);
					if (change.After == text)
						previous = change.Before;
				}

				// A whole material file, as the Blender add-on copies it, gives its graph.
				var graph = GraphFromMaterialFile(text, out var materialFile);
				if (graph != null)
					material.ReplaceGraph(graph, previous);
				else if (materialFile)
				{
					if (previous != null)
					{
						material.SetGraphWithoutUndo(previous);
						Rhino.RhinoApp.WriteLine(LOC.STR("The pasted Rhino material is not a Node-Based material, so it has no Cycles graph. The graph stays as it was."));
					}
					else
						Rhino.RhinoApp.WriteLine(LOC.STR("The pasted Rhino material is not a Node-Based material, so it has no Cycles graph. Use Undo to get the graph back."));
				}
				else
				{
					var clean = text.TrimStart(ByteOrderMark);
					if (material.HasGraphOrigin())
						material.ReplaceGraph(clean, previous);
					else if (clean != text)
						material.SetGraphWithoutUndo(clean);
				}
			});
		}

		/* Text copied from a file can start with one. */
		internal const char ByteOrderMark = (char)0xFEFF;

		/// <summary>
		/// The graph in the XML of a Node-Based material file (.rmtl), or null if the text is not
		/// one. materialFile tells whether the text is a material file of another type.
		/// </summary>
		internal static string GraphFromMaterialFile(string text, out bool materialFile)
		{
			materialFile = false;
			var body = Regex.Replace(text ?? string.Empty, "<\\?xml[^>]*\\?>", string.Empty).TrimStart(ByteOrderMark, ' ', '\t', '\r', '\n');
			if (!body.StartsWith("<xml", StringComparison.Ordinal))
				return null;

			try
			{
				var material = XElement.Parse(body).Element("material");
				materialFile = material != null;
				var parameter = material?.Descendants("parameter").FirstOrDefault(p => (string)p.Attribute("name") == GraphXmlField);
				return parameter?.Value;
			}
			catch (System.Xml.XmlException)
			{
				return null;
			}
		}

		/// <summary>
		/// The document's material of this id, wherever it is nested, such as in a Blend.
		/// RenderContent.FromId would also find a copy outside the document.
		/// </summary>
		internal static RenderMaterial FindInDocument(Rhino.RhinoDoc doc, Guid id)
		{
			return doc == null ? null : doc.RenderMaterials.SelectMany(m => WithChildren(m)).FirstOrDefault(m => m.Id == id);
		}

		private static IEnumerable<RenderMaterial> WithChildren(RenderContent content)
		{
			if (content is RenderMaterial material)
				yield return material;
			for (var child = content.FirstChild; child != null; child = child.NextSibling)
				foreach (var m in WithChildren(child))
					yield return m;
		}

		/* A whole material file pasted into the field stays there only until the field takes its graph. */
		private static string GraphToRender(string text)
		{
			var graph = GraphFromMaterialFile(text, out var materialFile);
			if (graph == null && !materialFile)
				return text;
			return string.IsNullOrWhiteSpace(graph) ? EmptyGraphXml : graph;
		}

		/* Files the graph reads, by node. */
		private static IEnumerable<(string Node, string File)> GraphFiles(CyclesGraphXml graph)
		{
			foreach (var type in new[] { "image_texture", "environment_texture", "ies_light" })
			{
				foreach (var node in graph.NodesOfType(type))
				{
					var file = graph.Value(node, "filename");
					if (!string.IsNullOrWhiteSpace(file))
						yield return (node, file);
				}
			}
		}

		/* The file, else where Rhino finds it, unpacking embedded files; null if not found. */
		private static string FoundFile(string file, Rhino.RhinoDoc doc)
		{
			if (string.IsNullOrWhiteSpace(file))
				return null;
			if (System.IO.File.Exists(file))
				return file;
			var found = doc == null ? null : Rhino.Render.Utilities.FindFile(doc, file, true);
			return !string.IsNullOrEmpty(found) && System.IO.File.Exists(found) ? found : null;
		}

		/* The graph with missing files replaced by where Rhino finds them. */
		private static string WithFoundFiles(string xml, Rhino.RhinoDoc doc)
		{
			var graph = doc == null ? null : CyclesGraphXml.Parse(GraphToRender(xml));
			if (graph == null)
				return xml;

			var changed = false;
			foreach (var (node, file) in GraphFiles(graph).ToList())
			{
				var path = FoundFile(file, doc);
				if (path != null && path != file)
				{
					graph.SetValue(node, "filename", path);
					changed = true;
				}
			}
			return changed ? graph.Xml() : xml;
		}

		/// <summary>
		/// The graph's files, so Save textures embeds them.
		/// </summary>
		public override IEnumerable<string> FilesToEmbed
		{
			get
			{
				var graph = CyclesGraphXml.Parse(GraphToRender(Fields.TryGetValue(GraphXmlField, out string xml) ? xml : string.Empty));
				if (graph == null)
					return Enumerable.Empty<string>();
				return GraphFiles(graph).Select(f => f.File).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			}
		}

		/// <summary>
		/// Whether the graph came from a Grasshopper 2 document, which a replaced graph drops.
		/// </summary>
		private bool HasGraphOrigin()
		{
			return (Fields.TryGetValue(DocumentField, out string document) && !string.IsNullOrEmpty(document)) ||
			       (Fields.TryGetValue(SourceField, out string source) && !string.IsNullOrEmpty(source)) ||
			       (Fields.TryGetValue(EditsField, out string edits) && !string.IsNullOrEmpty(edits));
		}

		public NodeBasedMaterial()
		{
			Fields.Add(GraphXmlField, string.Empty, GraphXmlPrompt);
			var source = Fields.Add(SourceField, string.Empty, "Source");
			var document = Fields.Add(DocumentField, string.Empty);
			var edits = Fields.Add(EditsField, string.Empty, "Edits");

			/* Hiding a field refreshes the content UI, which throws off the UI thread. The RDK
			 * copies materials there for previews; those copies never get a UI. */
			if (!Rhino.RhinoApp.InvokeRequired)
			{
				source.IsHiddenInAutoUI = true;
				document.IsHiddenInAutoUI = true;
				edits.IsHiddenInAutoUI = true;
			}
		}

		public override string TypeName => LOC.STR("Node-Based");

		public override string TypeDescription => LOC.STR("A Cycles shader node graph, edited in Grasshopper 2");

		public override bool Icon(Size size, out Bitmap bitmap)
		{
			bitmap = null;
			lock (material_icons)
			{
				if (!material_icons.TryGetValue(size, out var icon))
				{
					Image img = Rhino.Resources.Assets.Rhino.SystemDrawing.Bitmaps.TryGet(Rhino.Resources.ResourceIds.Svg_NodeBasedMaterialSvg, new Size(48, 48));
					if (img == null)
						return false;
					icon = new Bitmap(img);
					material_icons.Add(size, icon);
				}

				// Each caller gets its own copy, as a Bitmap must not be read on two threads at once.
				// RhinoCommon copies its pixels and leaves it to the garbage collector.
				bitmap = new Bitmap(icon);
			}
			return true;
		}

		public override bool VirtualIcon(Size size, out Bitmap bitmap)
		{
			return Icon(size, out bitmap);
		}

		protected override void OnAddUserInterfaceSections()
		{
			AddUserInterfaceSection(new NodeBasedMaterialSection());
			AddUserInterfaceSection(new CyclesGraphSurfaceSection());
			AddUserInterfaceSection(new CyclesGraphVolumeSection());
			AddUserInterfaceSection(new CyclesGraphDisplacementSection());
			AddAutomaticUserInterfaceSection("Parameters", 0);
		}

		/// <summary>
		/// Change one value of the graph, as the material editor does: in the open Grasshopper 2
		/// graph that writes this material if there is one, otherwise in the XML, kept as an edit
		/// for the stored document until Edit opens it. An open graph that is paused shows the
		/// value too, but the XML takes it.
		/// </summary>
		/// <param name="xml">The graph with the value changed.</param>
		/// <returns>false if the open graph keeps its own value.</returns>
		internal bool SetGraphValue(string xml, string node, string socket, string value)
		{
			var before = ValueText(node, socket);
			switch (ApplyEditInGrasshopper(Id, node, socket, value))
			{
				case 1:
					// Grasshopper 2 writes the material without undo, so the undo step goes through the graph.
					RecordValueUndo(node, socket, before, value);
					return true;
				case 2: return false;
			}

			var edits = Fields.TryGetValue(EditsField, out string text) ? text : string.Empty;
			var doc = DocumentAssoc;
			var undo = doc?.BeginUndoRecord(LOC.STR("Node-Based Value")) ?? 0;
			g_changing = true;
			try
			{
				BeginChange(ChangeContexts.UI);
				try
				{
					Fields.Set(GraphXmlField, xml);
					Fields.Set(EditsField, CyclesGraphXml.AddEdit(edits, node, socket, value));
				}
				finally
				{
					EndChange();
				}
			}
			finally
			{
				g_changing = false;
				if (undo != 0)
					doc.EndUndoRecord(undo);
			}
			return true;
		}

		/* The graph's value for an input as text, its default where the XML leaves it out. */
		private string ValueText(string node, string socket)
		{
			var xml = Fields.TryGetValue(GraphXmlField, out string text) && !string.IsNullOrWhiteSpace(text) ? text : EmptyGraphXml;
			var graph = CyclesGraphXml.Parse(xml);
			var type = graph?.NodeType(node);
			if (type == null)
				return null;
			return graph.Value(node, socket) ?? CyclesGraphXml.ReaderDefault(type, socket) ??
			       ccl.ShaderNodeTypes.Find(type)?.Inputs.FirstOrDefault(s => string.Equals(s.Name, socket, StringComparison.OrdinalIgnoreCase))?.Default;
		}

		/* A value change in the open Grasshopper 2 graph, and the value it replaced. */
		private sealed class ValueChange
		{
			public Guid Material;
			public string Node, Socket, Value, Replaced;

			public ValueChange Reversed() => new ValueChange { Material = Material, Node = Node, Socket = Socket, Value = Replaced, Replaced = Value };
		}

		private void RecordValueUndo(string node, string socket, string before, string after)
		{
			var doc = DocumentAssoc;
			if (doc == null || before == null || before == after)
				return;

			var undo = doc.BeginUndoRecord(LOC.STR("Node-Based Value"));
			try
			{
				doc.AddCustomUndoEvent(LOC.STR("Node-Based Value"), UndoValue, new ValueChange { Material = Id, Node = node, Socket = socket, Value = before, Replaced = after });
			}
			finally
			{
				if (undo != 0)
					doc.EndUndoRecord(undo);
			}
		}

		/* Undo and redo of a value set through the open graph; each records the other. */
		private static void UndoValue(object sender, Rhino.Commands.CustomUndoEventArgs e)
		{
			if (!(e.Tag is ValueChange change))
				return;

			e.Document.AddCustomUndoEvent(e.ActionDescription, UndoValue, change.Reversed());
			if (FindInDocument(e.Document, change.Material) is NodeBasedMaterial material)
				material.PutValue(change.Node, change.Socket, change.Value);
		}

		/* Through the open graph, or into the XML if the graph has been closed since. */
		private void PutValue(string node, string socket, string value)
		{
			if (ApplyEditInGrasshopper(Id, node, socket, value) != 0)
				return;

			var xml = Fields.TryGetValue(GraphXmlField, out string text) && !string.IsNullOrWhiteSpace(text) ? text : EmptyGraphXml;
			var graph = CyclesGraphXml.Parse(xml);
			if (graph == null)
				return;

			var edits = Fields.TryGetValue(EditsField, out string pending) ? pending : string.Empty;
			g_changing = true;
			try
			{
				BeginChange(ChangeContexts.Undo);
				try
				{
					Fields.Set(GraphXmlField, graph.WithValue(node, socket, value));
					Fields.Set(EditsField, CyclesGraphXml.AddEdit(edits, node, socket, value));
				}
				finally
				{
					EndChange();
				}
			}
			finally
			{
				g_changing = false;
			}
		}

		/// <summary>
		/// Replace the whole graph, such as with XML copied from Blender. Its Grasshopper 2 document
		/// and waiting edits belong to the old graph, so they go, and Edit imports the XML.
		/// </summary>
		/// <param name="previous">The graph before the field edit that brought this one, if known.
		/// It is put back first, so undoing the replacement goes back to the material as it was.</param>
		internal void ReplaceGraph(string xml, string previous = null)
		{
			if (previous != null)
				SetGraphWithoutUndo(previous);

			// Grasshopper 2 stores an open graph in the material before closing it, so undo brings
			// it back as it is now.
			var release = FindGraphEditing()?.GetMethod("ReleaseMaterial", new[] { typeof(Guid) });
			if (release != null)
				TryInvoke(release, new object[] { Id }, out _);

			// The output the graph came from stays named, braced as a material document writes it,
			// so that graph no longer writes this material and makes no new one either.
			var source = Fields.TryGetValue(SourceField, out string text) && Guid.TryParse(text, out var outputId) ? outputId.ToString("B") : string.Empty;

			// Its own undo step, as the field edit has ended by now.
			var doc = DocumentAssoc;
			var undo = doc?.BeginUndoRecord(LOC.STR("Replace Node-Based Graph")) ?? 0;
			g_changing = true;
			try
			{
				BeginChange(ChangeContexts.UI);
				try
				{
					Fields.Set(GraphXmlField, xml ?? string.Empty);
					Fields.Set(SourceField, source);
					Fields.Set(DocumentField, string.Empty);
					Fields.Set(EditsField, string.Empty);
				}
				finally
				{
					EndChange();
				}
			}
			finally
			{
				g_changing = false;
				if (undo != 0)
					doc.EndUndoRecord(undo);
			}
		}

		/// <summary>
		/// Set the graph outside any undo step, where the field edit being corrected has its own.
		/// </summary>
		private void SetGraphWithoutUndo(string xml)
		{
			g_changing = true;
			try
			{
				BeginChange(ChangeContexts.Program);
				try
				{
					Fields.Set(GraphXmlField, xml ?? string.Empty);
				}
				finally
				{
					EndChange();
				}
			}
			finally
			{
				g_changing = false;
			}
		}

		/// <summary>
		/// GraphEditing.ApplyEdit, if the Grasshopper 2 Cycles components are loaded: 0 when no
		/// open graph writes the material, 1 when the graph took the value, 2 when it keeps its own.
		/// </summary>
		private static int ApplyEditInGrasshopper(Guid materialId, string node, string socket, string value)
		{
			var apply = FindGraphEditing()?.GetMethod("ApplyEdit", new[] { typeof(Guid), typeof(string), typeof(string), typeof(string) });
			return apply != null && TryInvoke(apply, new object[] { materialId, node, socket, value }, out var result) ? (int)result : 0;
		}

		/* GraphEditing.ReloadMaterial: an open graph whose material undo changed opens again from it. */
		private static void ReloadInGrasshopper(Guid materialId)
		{
			var reload = FindGraphEditing()?.GetMethod("ReloadMaterial", new[] { typeof(Guid) });
			if (reload != null)
				TryInvoke(reload, new object[] { materialId }, out _);
		}

		/// <summary>
		/// Open the material's graph in Grasshopper 2, starting it if needed. The Grasshopper 2
		/// Cycles components do the work; RhinoCycles does not reference Grasshopper 2.
		/// </summary>
		/// <returns>false if the graph did not open; the command line says why.</returns>
		public static bool EditInGrasshopper(Guid materialId)
		{
			var editing = FindGraphEditing();
			if (editing == null && Rhino.RhinoDoc.ActiveDoc is Rhino.RhinoDoc doc)
			{
				// RunScript only posts the script while Rhino waits for input; this runs GH2 now.
				Rhino.RhinoApp.ExecuteCommand(doc, "_GH2");
				editing = FindGraphEditing();
			}

			var edit = editing?.GetMethod("EditMaterial", new[] { typeof(Guid) });
			if (edit == null)
			{
				Rhino.RhinoApp.WriteLine(LOC.STR("The Cycles components for Grasshopper 2 are not installed, so this graph cannot be edited."));
				return false;
			}

			// The command line has said why if it threw.
			if (!TryInvoke(edit, new object[] { materialId }, out var opened))
				return false;
			if ((bool)opened)
				return true;

			Rhino.RhinoApp.WriteLine(LOC.STR("Grasshopper 2 could not open the graph: the material is not a Node-Based material in the active document, or Grasshopper 2 did not start."));
			return false;
		}

		private static Type FindGraphEditing()
		{
			return AppDomain.CurrentDomain.GetAssemblies()
				.FirstOrDefault(a => a.GetName().Name == "G2CyclesComponents")
				?.GetType("CyclesComponents.GraphEditing");
		}

		/// <summary>
		/// Call a GraphEditing method. With ccycles missing or too old the Cycles shader nodes do not
		/// load, and it throws; the command line then says why.
		/// </summary>
		/// <returns>false if it threw.</returns>
		private static bool TryInvoke(MethodInfo method, object[] args, out object result)
		{
			try
			{
				result = method.Invoke(null, args);
				return true;
			}
			catch (TargetInvocationException ex)
			{
				var reason = ex.GetBaseException();
				var unavailable = reason is TypeLoadException || reason is BadImageFormatException;
				Rhino.RhinoApp.WriteLine(string.Format(unavailable
					? LOC.STR("The Cycles shader nodes are not available, so Grasshopper 2 cannot work on this graph: {0}")
					: LOC.STR("Grasshopper 2 failed on this graph: {0}"), reason.Message));
				result = null;
				return false;
			}
		}

		/// <summary>
		/// Changing another material to Node-Based starts the graph from that material: a Principled
		/// BSDF from its physically based values and image textures, see <see cref="GraphFromMaterial"/>.
		/// </summary>
		public override MatchDataResult MatchData(RenderContent oldContent)
		{
			var result = base.MatchData(oldContent);
			if (oldContent is NodeBasedMaterial || !(oldContent is RenderMaterial old))
				return result;

			var xml = GraphFromMaterial(old);
			if (xml == null)
				return result;

			g_changing = true;
			try
			{
				Fields.Set(GraphXmlField, xml);
			}
			finally
			{
				g_changing = false;
			}
			return MatchDataResult.Some;
		}

		/* RhinoFullNxt's IOR for the specular of an opaque material. */
		private const double DielectricIor = 1.5;

		/// <summary>
		/// A Principled BSDF graph from a material, as RhinoFullNxt converts it for Raytraced.
		/// </summary>
		private static string GraphFromMaterial(RenderMaterial old)
		{
			var material = old.ToMaterial(RenderTexture.TextureGeneration.Skip);
			if (material == null)
				return null;
			var wasPhysicallyBased = material.IsPhysicallyBased;
			var customEmission = material.EmissionColor;
			if (!wasPhysicallyBased)
				material.ToPhysicallyBased();
			var pbr = material.PhysicallyBased;
			if (pbr == null)
				return null;

			var doc = old.DocumentAssoc ?? Rhino.RhinoDoc.ActiveDoc;
			var gamma = PreProcessGamma(doc);
			double[] Linear(Rhino.Display.Color4f c) => new[] { Math.Pow(Math.Max(0f, c.R), gamma), Math.Pow(Math.Max(0f, c.G), gamma), Math.Pow(Math.Max(0f, c.B), gamma) };
			double[] Mix(double[] a, double[] b, double t) => new[] { a[0] + t * (b[0] - a[0]), a[1] + t * (b[1] - a[1]), a[2] + t * (b[2] - a[2]) };
			double[] Tint(double amount, double[] colour) => Mix(new[] { 1.0, 1.0, 1.0 }, colour, Clamp(amount));

			var nodes = new List<XElement>();
			var links = new List<(string From, string To)>();
			var textures = new GraphTextures(old, doc, gamma, nodes, links);

			var productPreset = doc != null &&
				RenderPresetHelpers.ProductPreset(Utilities.GetEngineDocumentSettings(doc.RuntimeSerialNumber)) == RenderPresetHelpers.Presets.Product;
			if (productPreset && wasPhysicallyBased && CyclesShader.WhatMaterial(old, material) == CyclesShader.ProbableMaterial.Gem)
			{
				textures.ReportLeftOut();
				return GemGraph(Linear(pbr.BaseColor), Clamp(pbr.OpacityRoughness), pbr.OpacityIOR);
			}

			var transmission = Clamp(1.0 - pbr.Opacity);
			var subsurface = Clamp(pbr.Subsurface);

			// 4.x has no SSS colour, so it is mixed into the base colour.
			var baseColour = Mix(Linear(pbr.BaseColor), Linear(pbr.SubsurfaceScatteringColor), subsurface * (1.0 - transmission));
			// 4.x has no transmission roughness or IOR of its own; both follow transmission.
			var roughness = Clamp(pbr.Roughness);
			roughness += transmission * (Clamp(pbr.OpacityRoughness) - roughness);
			var ior = DielectricIor + transmission * (pbr.OpacityIOR - DielectricIor);
			var radius = pbr.SubsurfaceScatteringRadius;

			// Except under the Product preset, Raytraced lets shadow rays through as much as the
			// material transmits, tinted by its base colour, and cuts alpha out around that.
			var colouredShadow = transmission > 0.0 && doc != null && !productPreset;
			var alpha = Clamp(pbr.Alpha);

			var node = new XElement("principled_bsdf",
				new XAttribute("name", "principled_bsdf"),
				new XAttribute("base_color", Format(baseColour)),
				new XAttribute("metallic", Format(Clamp(pbr.Metallic))),
				new XAttribute("roughness", Format(roughness)),
				new XAttribute("ior", Format(ior)),
				new XAttribute("alpha", Format(colouredShadow ? 1.0 : alpha)),
				new XAttribute("specular_ior_level", Format(pbr.Specular)),
				new XAttribute("specular_tint", Format(Tint(pbr.SpecularTint, baseColour))),
				new XAttribute("anisotropic", Format(Clamp(pbr.Anisotropic))),
				new XAttribute("anisotropic_rotation", Format(pbr.AnisotropicRotation)),
				new XAttribute("transmission_weight", Format(transmission)),
				new XAttribute("sheen_weight", Format(Clamp(pbr.Sheen))),
				new XAttribute("sheen_tint", Format(Tint(pbr.SheenTint, baseColour))),
				// Rhino draws its clearcoat at a quarter; Coat Weight is unscaled.
				new XAttribute("coat_weight", Format(0.25 * Clamp(pbr.Clearcoat))),
				new XAttribute("coat_roughness", Format(Clamp(pbr.ClearcoatRoughness))),
				new XAttribute("subsurface_method", "random_walk_skin"),
				new XAttribute("subsurface_weight", Format(subsurface > 0.0 ? 1.0 : 0.0)),
				new XAttribute("subsurface_scale", Format(subsurface)),
				new XAttribute("subsurface_radius", Format(radius, radius, radius)));

			// A physically based material has the emission strength folded into the colour; the
			// custom path of Raytraced takes any other's emission colour at strength 1.
			double[] emission = null;
			var strength = 1.0;
			if (wasPhysicallyBased)
			{
				strength = old.Fields.TryGetValue("intensity", out double intensity) ? intensity
					: old.Fields.TryGetValue("emission-multiplier", out double multiplier) ? multiplier : 0.0;
				if (strength > 0.0)
				{
					var e = pbr.Emission;
					emission = Linear(new Rhino.Display.Color4f((float)(e.R / strength), (float)(e.G / strength), (float)(e.B / strength), 1f));
				}
			}
			else
				emission = Linear(new Rhino.Display.Color4f(customEmission));

			if (emission != null && emission.Any(c => c > 0.0))
			{
				node.Add(new XAttribute("emission_color", Format(emission)));
				node.Add(new XAttribute("emission_strength", Format(strength)));
			}

			nodes.Add(node);
			var surface = "principled_bsdf BSDF";

			var baseTexture = textures.Colour("base_color", StdCS.PbrBaseColor, StdCS.Diffuse, pbr.BaseColor, out var baseAlpha);
			if (baseTexture != null)
			{
				var sssWeight = subsurface * (1.0 - transmission);
				if (sssWeight > 0.0)
				{
					nodes.Add(new XElement("mix_color", new XAttribute("name", "subsurface_color_mix"),
						new XAttribute("fac", Format(sssWeight)), new XAttribute("b", Format(Linear(pbr.SubsurfaceScatteringColor)))));
					links.Add((baseTexture, "subsurface_color_mix a"));
					links.Add(("subsurface_color_mix result", "principled_bsdf base_color"));
				}
				else
					links.Add((baseTexture, "principled_bsdf base_color"));
			}

			foreach (var (key, slot, value, input) in new[]
			{
				("metallic", StdCS.PbrMetallic, Clamp(pbr.Metallic), "metallic"),
				("specular", StdCS.PbrSpecular, pbr.Specular, "specular_ior_level"),
				("sheen", StdCS.PbrSheen, Clamp(pbr.Sheen), "sheen_weight"),
				("coat_roughness", StdCS.PbrClearcoatRoughness, Clamp(pbr.ClearcoatRoughness), "coat_roughness"),
				("anisotropic", StdCS.PbrAnisotropic, Clamp(pbr.Anisotropic), "anisotropic"),
				("anisotropic_rotation", StdCS.PbrAnisotropicRotation, pbr.AnisotropicRotation, "anisotropic_rotation"),
			})
			{
				var output = textures.Value(key, slot, value);
				if (output != null)
					links.Add((output, "principled_bsdf " + input));
			}

			// Anisotropy follows the UV map's tangent, as in Raytraced.
			if (Clamp(pbr.Anisotropic) > 0.0 || links.Any(l => l.To == "principled_bsdf anisotropic"))
			{
				nodes.Add(new XElement("tangent", new XAttribute("name", "uv_tangent"), new XAttribute("direction_type", "uv_map"), new XAttribute("attribute", "uvmap1")));
				links.Add(("uv_tangent tangent", "principled_bsdf tangent"));
			}

			var roughnessTexture = textures.Value("roughness", StdCS.PbrRoughness, Clamp(pbr.Roughness));
			if (roughnessTexture != null)
			{
				if (transmission > 0.0)
				{
					nodes.Add(new XElement("mix_float", new XAttribute("name", "roughness_transmission_mix"),
						new XAttribute("fac", Format(transmission)), new XAttribute("b", Format(Clamp(pbr.OpacityRoughness)))));
					links.Add((roughnessTexture, "roughness_transmission_mix a"));
					links.Add(("roughness_transmission_mix result", "principled_bsdf roughness"));
				}
				else
					links.Add((roughnessTexture, "principled_bsdf roughness"));
			}

			var coatTexture = textures.Value("coat", StdCS.PbrClearcoat, Clamp(pbr.Clearcoat));
			if (coatTexture != null)
			{
				nodes.Add(new XElement("math", new XAttribute("name", "coat_weight"), new XAttribute("math_type", "multiply"), new XAttribute("value2", Format(0.25))));
				links.Add((coatTexture, "coat_weight value1"));
				links.Add(("coat_weight value", "principled_bsdf coat_weight"));
			}

			if (wasPhysicallyBased && strength > 0.0)
			{
				// An emission texture over black emits white, as in Raytraced.
				var e = pbr.Emission;
				var over = new Rhino.Display.Color4f((float)(e.R / strength), (float)(e.G / strength), (float)(e.B / strength), 1f);
				if (over.R <= 0f && over.G <= 0f && over.B <= 0f)
					over = Rhino.Display.Color4f.White;
				var emissionTexture = textures.Colour("emission", StdCS.PbrEmission, StdCS.PbrEmission, over, out _);
				if (emissionTexture != null)
				{
					links.Add((emissionTexture, "principled_bsdf emission_color"));
					// The display look takes the flat colour.
					node.SetAttributeValue("emission_color", Format(emission));
					node.SetAttributeValue("emission_strength", Format(strength));
				}
			}
			else
				textures.Skip(StdCS.PbrEmission);

			var bump = textures.Normal("bump", StdCS.Bump);
			if (bump != null)
				links.Add((bump, "principled_bsdf normal"));
			var coatBump = textures.Normal("coat_bump", StdCS.PbrClearcoatBump);
			if (coatBump != null)
				links.Add((coatBump, "principled_bsdf coat_normal"));

			// Raytraced takes the base colour texture's alpha as base alpha + alpha - 1.
			var alphaTexture = textures.Value("alpha", StdCS.PbrAlpha, alpha);
			if (baseAlpha != null && pbr.UseBaseColorTextureAlphaForObjectAlphaTransparencyTexture)
			{
				if (alphaTexture == null && alpha >= 1.0)
					alphaTexture = baseAlpha;
				else
				{
					nodes.Add(new XElement("math", new XAttribute("name", "object_alpha_sum"), new XAttribute("math_type", "add"), new XAttribute("value2", Format(alpha))));
					nodes.Add(new XElement("math", new XAttribute("name", "object_alpha"), new XAttribute("math_type", "subtract"), new XAttribute("value2", Format(1.0))));
					links.Add((baseAlpha, "object_alpha_sum value1"));
					if (alphaTexture != null)
						links.Add((alphaTexture, "object_alpha_sum value2"));
					links.Add(("object_alpha_sum value", "object_alpha value1"));
					alphaTexture = "object_alpha value";
				}
			}
			if (alphaTexture != null && !colouredShadow)
				links.Add((alphaTexture, "principled_bsdf alpha"));

			if (colouredShadow)
			{
				// One transmission for the BSDF and the shadow, as in Raytraced.
				nodes.Add(new XElement("value", new XAttribute("name", "transmission"), new XAttribute("value", Format(transmission))));
				nodes.Add(new XElement("light_path", new XAttribute("name", "light_path")));
				nodes.Add(new XElement("math", new XAttribute("name", "coloured_shadow_switch"), new XAttribute("math_type", "multiply")));
				nodes.Add(new XElement("transparent_bsdf", new XAttribute("name", "coloured_shadow"), new XAttribute("color", Format(Linear(pbr.BaseColor)))));
				// Fac is linked; 0 is what camera rays see, which the Rendered mode look follows.
				nodes.Add(new XElement("mix_closure", new XAttribute("name", "coloured_shadow_mix"), new XAttribute("fac", "0")));
				links.Add(("transmission value", "principled_bsdf transmission_weight"));
				links.Add(("transmission value", "coloured_shadow_switch value2"));
				links.Add(("light_path is_shadow_ray", "coloured_shadow_switch value1"));
				links.Add(("coloured_shadow_switch value", "coloured_shadow_mix fac"));
				links.Add(("principled_bsdf BSDF", "coloured_shadow_mix closure1"));
				links.Add(("coloured_shadow BSDF", "coloured_shadow_mix closure2"));
				if (baseTexture != null)
					links.Add((baseTexture, "coloured_shadow color"));
				surface = "coloured_shadow_mix closure";

				if (alpha < 1.0 || alphaTexture != null)
				{
					nodes.Add(new XElement("transparent_bsdf", new XAttribute("name", "alpha_cutter"), new XAttribute("color", "1 1 1")));
					nodes.Add(new XElement("mix_closure", new XAttribute("name", "alpha_cutter_mix"), new XAttribute("fac", Format(alpha))));
					links.Add(("alpha_cutter BSDF", "alpha_cutter_mix closure1"));
					links.Add((surface, "alpha_cutter_mix closure2"));
					if (alphaTexture != null)
						links.Add((alphaTexture, "alpha_cutter_mix fac"));
					surface = "alpha_cutter_mix closure";
				}
			}
			links.Add((surface, "output surface"));

			textures.ReportLeftOut();
			return GraphXml(nodes, links);
		}

		/// <summary>
		/// RhinoFullNxt's gem for the Product preset: glass split into red, green and blue at IORs
		/// spread by the dispersion, with undivided glass mixed in for other rays than the camera's.
		/// All of it is tinted by the square root of the base colour, as light passes two surfaces.
		/// </summary>
		private static string GemGraph(double[] baseColour, double roughness, double opacityIor)
		{
			var baseIor = Math.Max(opacityIor, 1.001);
			var dispersion = 0.045 * Math.Max(1.0 - roughness, 0.0);
			var tint = baseColour.Select(Math.Sqrt).ToArray();
			XElement Glass(string name, string colour, double ior) => new XElement("glass_bsdf", new XAttribute("name", name),
				new XAttribute("color", colour), new XAttribute("IOR", Format(ior)), new XAttribute("roughness", Format(roughness)));

			var nodes = new List<XElement>
			{
				Glass("gem_red_channel", Format(new[] { tint[0], 0.0, 0.0 }), Math.Max(baseIor - dispersion, 1.001)),
				Glass("gem_green_channel", Format(new[] { 0.0, tint[1], 0.0 }), baseIor),
				Glass("gem_blue_channel", Format(new[] { 0.0, 0.0, tint[2] }), baseIor + dispersion),
				Glass("gem_core", Format(tint), baseIor),
				new XElement("add_closure", new XAttribute("name", "gem_add_rg_channels")),
				new XElement("add_closure", new XAttribute("name", "gem_add_rgb_channels")),
				new XElement("light_path", new XAttribute("name", "gem_light_path")),
				// Fac is linked; the Rendered mode look follows the undivided glass.
				new XElement("mix_closure", new XAttribute("name", "gem_camera_ray_mix"), new XAttribute("fac", "0")),
				new XElement("mix_closure", new XAttribute("name", "gem_final_mix"), new XAttribute("fac", "0.75")),
			};
			var links = new List<(string From, string To)>
			{
				("gem_red_channel BSDF", "gem_add_rg_channels closure1"),
				("gem_green_channel BSDF", "gem_add_rg_channels closure2"),
				("gem_add_rg_channels closure", "gem_add_rgb_channels closure1"),
				("gem_blue_channel BSDF", "gem_add_rgb_channels closure2"),
				("gem_light_path is_camera_ray", "gem_camera_ray_mix fac"),
				("gem_core BSDF", "gem_camera_ray_mix closure1"),
				("gem_add_rgb_channels closure", "gem_camera_ray_mix closure2"),
				("gem_camera_ray_mix closure", "gem_final_mix closure1"),
				("gem_add_rgb_channels closure", "gem_final_mix closure2"),
				("gem_final_mix closure", "output surface"),
			};
			return GraphXml(nodes, links);
		}

		/// <summary>
		/// A material's image textures as Image Texture nodes, sampled as Raytraced samples them.
		/// </summary>
		private sealed class GraphTextures
		{
			/* The Bump node's default filter width, which Raytraced keeps. */
			private const double BumpFilterWidth = 0.1;

			private readonly RenderMaterial _material;
			private readonly Rhino.RhinoDoc _doc;
			private readonly double _gamma;
			private readonly List<XElement> _nodes;
			private readonly List<(string From, string To)> _links;
			private readonly HashSet<string> _shared = new HashSet<string>(StringComparer.Ordinal);
			// Textures carried over or skipped.
			private readonly HashSet<Guid> _used = new HashSet<Guid>();
			private readonly List<string> _missing = new List<string>();

			/* An image's colour and, unless it is 1 throughout, its alpha. */
			private sealed class Sample
			{
				public string Colour;
				public string Alpha;
				public bool RhinoCoordinates;
			}

			public GraphTextures(RenderMaterial material, Rhino.RhinoDoc doc, double gamma, List<XElement> nodes, List<(string From, string To)> links)
			{
				_material = material;
				_doc = doc;
				_gamma = gamma;
				_nodes = nodes;
				_links = links;
			}

			/* A colour slot's texture, else fallback's, over its value; null if none. */
			public string Colour(string key, StdCS slot, StdCS fallback, Rhino.Display.Color4f value, out string alpha)
			{
				alpha = null;
				var texture = Texture(slot, out var amount) ?? (fallback != slot ? Texture(fallback, out amount) : null);
				var image = texture == null ? null : Image(key, texture);
				if (image == null)
					return null;
				alpha = image.Alpha;

				var output = Over(key, "mix_color", Format(value.R, value.G, value.B), image, amount);
				if (_gamma == 1.0)
					return output;
				var gamma = key + "_gamma";
				_nodes.Add(new XElement("gamma", new XAttribute("name", gamma), new XAttribute("gamma", Format(_gamma))));
				_links.Add((output, gamma + " color"));
				return gamma + " color";
			}

			/* A value slot's texture over its value; null if none. */
			public string Value(string key, StdCS slot, double value)
			{
				var texture = Texture(slot, out var amount);
				var image = texture == null ? null : Image(key, texture);
				return image == null ? null : Over(key, "mix_float", Format(value), image, amount);
			}

			/* The normal a bump or normal map texture gives; null if none. */
			public string Normal(string key, StdCS slot)
			{
				var texture = Texture(slot, out var amount);
				var image = texture == null ? null : Image(key, texture);
				if (image == null)
					return null;

				var settings = RcCore.It.AllSettings;
				if (texture.IsNormalMap())
				{
					var normalMap = key + "_normal_map";
					_nodes.Add(new XElement("normal_map", new XAttribute("name", normalMap), new XAttribute("attribute", UvMapName(texture)),
						new XAttribute("strength", Format(amount * settings.NormalStrengthFactor))));
					_links.Add((image.Colour, normalMap + " color"));
					return normalMap + " normal";
				}

				var bump = key;
				var element = new XElement("bump", new XAttribute("name", bump),
					new XAttribute("strength", Format(Math.Abs(amount) * settings.BumpStrengthFactor * Shaders.RhinoFullNxt.DisplayBumpMatchFactor)));
				// A UV map node steps bump samples by the filter width: use 1 and scale the distance.
				if (image.RhinoCoordinates)
					element.Add(new XAttribute("distance", Format(settings.BumpDistance)));
				else
					element.Add(new XAttribute("distance", Format(settings.BumpDistance / BumpFilterWidth)), new XAttribute("filter_width", Format(1.0)));
				if (amount < 0.0)
					element.Add(new XAttribute("invert", "true"));
				_nodes.Add(element);
				_links.Add((image.Colour, bump + " height"));
				return bump + " normal";
			}

			/* Leaves a slot's texture out of the left-out report. */
			public void Skip(StdCS slot)
			{
				var texture = _material.GetTextureFromUsage(slot);
				if (texture != null)
					_used.Add(texture.Id);
			}

			/* Names textures that did not carry over, and missing image files, on the command line. */
			public void ReportLeftOut()
			{
				var names = new List<string>();
				for (var child = _material.FirstChild; child != null; child = child.NextSibling)
				{
					if (child is RenderTexture texture && !_used.Contains(texture.Id) && _material.ChildSlotOn(texture.ChildSlotName))
						names.Add(string.IsNullOrEmpty(texture.Name) ? texture.TypeName : texture.Name);
				}
				if (names.Count > 0)
					Rhino.RhinoApp.WriteLine(string.Format(LOC.STR("The Node-Based graph leaves out these textures, which Change Type cannot carry over yet: {0}"), string.Join(", ", names)));
				if (_missing.Count > 0)
					Rhino.RhinoApp.WriteLine(string.Format(LOC.STR("The Node-Based graph uses these image files, which cannot be found: {0}"), string.Join(", ", _missing)));
			}

			/* The texture switched on in a slot, or null, and its amount. */
			private RenderTexture Texture(StdCS slot, out double amount)
			{
				amount = 0.0;
				var texture = _material.GetTextureFromUsage(slot);
				if (texture == null || !_material.GetTextureOnFromUsage(slot))
					return null;
				amount = _material.GetTextureAmountFromUsage(slot) / 100.0;
				return texture;
			}

			/* An Image Texture node for the texture; null if it is not an image file on a supported projection. */
			private Sample Image(string key, RenderTexture texture)
			{
				var fields = texture.Fields;
				if ((texture.TypeId != ContentUuids.BitmapTextureType && texture.TypeId != ContentUuids.SimpleBitmapTextureType) ||
				    !fields.TryGetValue("filename", out string file) || string.IsNullOrWhiteSpace(file))
					return null;

				var vector = Coordinates(key, texture, out var rhinoCoordinates);
				if (vector == null)
					return null;

				// A missing file stays, magenta as in Raytraced.
				var found = FoundFile(file, _doc);
				if (found == null)
				{
					found = file;
					if (!_missing.Contains(file))
						_missing.Add(file);
				}

				var useAlpha = !fields.TryGetValue("use-alpha-channel", out bool alphaChannel) || alphaChannel;
				if (fields.TryGetValue("alpha-transparency", out bool alphaTransparency))
					useAlpha |= alphaTransparency;
				var clipped = texture.GetWrapType() != TextureWrapType.Repeating;

				var name = key + "_texture";
				var image = new XElement("image_texture", new XAttribute("name", name),
					new XAttribute("filename", found),
					// Colours get the document's gamma instead, as in Raytraced.
					new XAttribute("colorspace", "data"),
					new XAttribute("interpolation", !fields.TryGetValue("filter", out bool filter) || filter ? "cubic" : "closest"));
				if (clipped)
					image.Add(new XAttribute("extension", "black"));
				if (!useAlpha)
					image.Add(new XAttribute("alpha_type", "ignore"));
				if (fields.TryGetValue("mirror-alternate-tiles", out bool alternate) && alternate)
					image.Add(new XAttribute("alternate_tiles", "true"));

				_nodes.Add(image);
				_links.Add((vector, name + " vector"));
				_used.Add(texture.Id);

				// Raytraced mixes by the alpha, which is 0 outside a clipped image even when ignored.
				var alpha = (useAlpha && MayHaveAlpha(found)) || clipped ? name + " alpha" : null;
				if (fields.TryGetValue("has-transparent-color", out bool masked) && masked)
					alpha = Mask(key, texture, name + " color", name + " alpha");
				return new Sample { Colour = Adjusted(key, texture, name + " color"), Alpha = alpha, RhinoCoordinates = rhinoCoordinates };
			}

			/* False only for files known to have no alpha: JPEG, Radiance HDR, and PNG without an alpha channel or tRNS. */
			private static bool MayHaveAlpha(string file)
			{
				try
				{
					using (var stream = System.IO.File.OpenRead(file))
					using (var reader = new System.IO.BinaryReader(stream))
					{
						var head = reader.ReadBytes(8);
						if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
							return false;
						if (head.Length >= 3 && head[0] == '#' && head[1] == '?' && head[2] == 'R')
							return false;
						if (head.Length < 8 || head[0] != 0x89 || head[1] != 'P' || head[2] != 'N' || head[3] != 'G')
							return true;

						while (stream.Position + 8 <= stream.Length)
						{
							var size = reader.ReadBytes(4);
							var length = ((long)size[0] << 24) | ((long)size[1] << 16) | ((long)size[2] << 8) | size[3];
							var type = System.Text.Encoding.ASCII.GetString(reader.ReadBytes(4));
							if (type == "IHDR")
							{
								// Colour types 4 and 6 have an alpha channel.
								var header = reader.ReadBytes(13);
								if (header.Length < 13 || header[9] == 4 || header[9] == 6)
									return true;
								stream.Position += length - 13 + 4;
							}
							else if (type == "tRNS")
								return true;
							else if (type == "IDAT" || type == "IEND")
								return false;
							else
								stream.Position += length + 4;
						}
						return true;
					}
				}
				catch (Exception)
				{
					// Missing or unreadable: keep the alpha.
					return true;
				}
			}

			/* Where the texture is sampled: Rhino's coordinates, or a UV map for a later mapping channel. */
			private string Coordinates(string key, RenderTexture texture, out bool rhinoCoordinates)
			{
				rhinoCoordinates = true;
				string source;
				switch (texture.GetProjectionMode())
				{
					case TextureProjectionMode.MappingChannel when texture.GetMappingChannel() <= 1:
						source = RhinoCoordinates() + " uv";
						break;
					case TextureProjectionMode.MappingChannel:
						var uvMap = UvMapName(texture);
						source = "texture_" + uvMap;
						if (_shared.Add(source))
							_nodes.Add(new XElement("uvmap", new XAttribute("name", source), new XAttribute("attribute", uvMap)));
						source += " uv";
						rhinoCoordinates = false;
						break;
					case TextureProjectionMode.Wcs:
						source = RhinoCoordinates() + " object";
						break;
					case TextureProjectionMode.WcsBox:
						source = RhinoCoordinates() + " wcsbox";
						break;
					default:
						return null;
				}

				var mapping = Mapping(key + "_mapping", texture);
				if (mapping == null)
					return source;
				_nodes.Add(mapping);
				_links.Add((source, key + "_mapping vector"));
				return key + "_mapping vector";
			}

			/* Rhino's texture coordinates, with WCS in object space, as Raytraced sets them. */
			private string RhinoCoordinates()
			{
				const string name = "texture_coordinates";
				if (_shared.Add(name))
					_nodes.Add(new XElement("rhino_texture_coordinate", new XAttribute("name", name)));
				return name;
			}

			/// <summary>
			/// A Mapping node for repeat, offset and rotation, or null. Rhino maps p to S R (p - offset);
			/// Cycles' Texture mapping takes the offset, R transposed and 1 / repeat.
			/// </summary>
			private static XElement Mapping(string name, RenderTexture texture)
			{
				var m = texture.LocalMappingTransform;
				var repeat = texture.GetRepeat();
				var r = new[] { repeat.X, repeat.Y, repeat.Z };
				if (Math.Abs(r[0]) < 1e-12 || Math.Abs(r[1]) < 1e-12)
					return null;

				// R is m's rows over the repeat; the offset is -R^T S^-1 times m's translation. A flat
				// repeat, as 2D textures have, leaves R's last row to the others; image lookups ignore z.
				var flat = Math.Abs(r[2]) < 1e-9;
				var rotation = new double[3, 3];
				var offset = new double[3];
				for (var i = 0; i < 3; i++)
				{
					for (var j = 0; j < 3; j++)
					{
						if (i == 2 && flat)
						{
							rotation[i, j] = rotation[0, (j + 1) % 3] * rotation[1, (j + 2) % 3] - rotation[0, (j + 2) % 3] * rotation[1, (j + 1) % 3];
							continue;
						}
						rotation[i, j] = m[i, j] / r[i];
						offset[j] -= rotation[i, j] * m[i, 3] / r[i];
					}
				}
				if (flat)
					r[2] = 1.0;

				// Cycles' Euler angles, R = Rz Ry Rx, of R transposed.
				double Rt(int i, int j) => rotation[j, i];
				var sinY = Math.Max(-1.0, Math.Min(1.0, -Rt(2, 0)));
				var y = Math.Asin(sinY);
				double x, z;
				if (Math.Abs(sinY) < 0.99999)
				{
					x = Math.Atan2(Rt(2, 1), Rt(2, 2));
					z = Math.Atan2(Rt(1, 0), Rt(0, 0));
				}
				else
				{
					x = 0.0;
					z = Math.Atan2(-Rt(0, 1), Rt(1, 1));
				}

				var scale = new[] { 1.0 / r[0], 1.0 / r[1], 1.0 / r[2] };
				bool Zero(double v) => Math.Abs(v) < 1e-9;
				if (offset.All(Zero) && Zero(x) && Zero(y) && Zero(z) && scale.All(s => Zero(s - 1.0)))
					return null;

				return new XElement("mapping", new XAttribute("name", name), new XAttribute("mapping_type", "texture"),
					new XAttribute("location", Precise(offset)),
					new XAttribute("rotation", Precise(x, y, z)),
					new XAttribute("scale", Precise(scale)));
			}

			/* The image's alpha, cut where it matches the transparent colour, as Raytraced masks it. */
			private string Mask(string key, RenderTexture texture, string colour, string alpha)
			{
				var fields = texture.Fields;
				var maskColour = fields.TryGetValue("transparent-color", out Rhino.Display.Color4f c) ? c : Rhino.Display.Color4f.White;
				var sensitivity = fields.TryGetValue("transparent-color-sensitivity", out double s) ? s : 0.0;
				// Raytraced compares the image with the colour made linear.
				var mask = ccl.float4.SrgbToLinear(new ccl.float4(maskColour.R, maskColour.G, maskColour.B, 1f));

				var difference = key + "_mask_difference";
				var absolute = key + "_mask_absolute";
				var mean = key + "_mask_mean";
				var keep = key + "_mask";
				var masked = key + "_masked_alpha";
				_nodes.Add(new XElement("vector_math", new XAttribute("name", difference), new XAttribute("math_type", "subtract"), new XAttribute("vector2", Format(mask.x, mask.y, mask.z))));
				_nodes.Add(new XElement("vector_math", new XAttribute("name", absolute), new XAttribute("math_type", "absolute")));
				_nodes.Add(new XElement("vector_math", new XAttribute("name", mean), new XAttribute("math_type", "dot_product"), new XAttribute("vector2", Format(1.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0))));
				_nodes.Add(new XElement("math", new XAttribute("name", keep), new XAttribute("math_type", "less_than"), new XAttribute("value1", Format(sensitivity))));
				_nodes.Add(new XElement("math", new XAttribute("name", masked), new XAttribute("math_type", "multiply")));
				_links.Add((colour, difference + " vector1"));
				_links.Add((difference + " vector", absolute + " vector1"));
				_links.Add((absolute + " vector", mean + " vector1"));
				_links.Add((mean + " value", keep + " value2"));
				_links.Add((alpha, masked + " value1"));
				_links.Add((keep + " value", masked + " value2"));
				return masked + " value";
			}

			/* The image's colour through the texture's adjustments, as Raytraced applies them. */
			private string Adjusted(string key, RenderTexture texture, string colour)
			{
				var fields = texture.Fields;
				bool On(string field) => fields.TryGetValue(field, out bool on) && on;
				float Number(string field, float fallback) => fields.TryGetValue(field, out double v) ? (float)v : fallback;

				var grayscale = On("rdk-texture-adjust-grayscale");
				var invert = On("rdk-texture-adjust-invert");
				var clamp = On("rdk-texture-adjust-clamp");
				var scaleToClamp = On("rdk-texture-adjust-scale-to-clamp");
				var multiplier = Number("rdk-texture-adjust-multiplier", 1f);
				var clampMin = Number("rdk-texture-adjust-clamp-min", 0f);
				var clampMax = Number("rdk-texture-adjust-clamp-max", 1f);
				var gain = Number("rdk-texture-adjust-gain", 0.5f);
				var gamma = Number("rdk-texture-adjust-gamma", 1f);
				var saturation = Number("rdk-texture-adjust-saturation", 1f);
				var hueShift = Number("rdk-texture-adjust-hue-shift", 0f);
				if (!grayscale && !invert && !clamp && !scaleToClamp && multiplier == 1f && clampMin == 0f && clampMax == 1f &&
				    gain == 0.5f && gamma == 1f && saturation == 1f && hueShift == 0f)
					return colour;

				string Bool(bool b) => b ? "true" : "false";
				var name = key + "_adjustment";
				_nodes.Add(new XElement("rhino_texture_adjustment_texture", new XAttribute("name", name),
					new XAttribute("grayscale", Bool(grayscale)), new XAttribute("invert", Bool(invert)),
					new XAttribute("clamp", Bool(clamp)), new XAttribute("scale_to_clamp", Bool(scaleToClamp)),
					new XAttribute("multiplier", Format(multiplier)), new XAttribute("clamp_min", Format(clampMin)),
					new XAttribute("clamp_max", Format(clampMax)), new XAttribute("gain", Format(gain)),
					new XAttribute("gamma", Format(gamma)), new XAttribute("saturation", Format(saturation)),
					new XAttribute("hue_shift", Format(hueShift)), new XAttribute("is_hdr", Bool(texture.IsHdrCapable()))));
				_links.Add((colour, name + " color"));

				// As a colour, number inputs take the vector's luminance, as in Raytraced.
				var asColour = key + "_adjusted";
				_nodes.Add(new XElement("gamma", new XAttribute("name", asColour), new XAttribute("gamma", Format(1.0))));
				_links.Add((name + " out_color", asColour + " color"));
				return asColour + " color";
			}

			/* Rhino's UV map for the texture's mapping channel, as CyclesTextureImage names it. */
			private static string UvMapName(RenderTexture texture) => $"uvmap{Math.Max(texture.GetMappingChannel(), 1)}";

			/* The image over a slot's value by the amount and its alpha, as Raytraced mixes them. */
			private string Over(string key, string mixType, string value, Sample image, double amount)
			{
				amount = Clamp(amount);
				if (amount >= 1.0 && image.Alpha == null)
					return image.Colour;

				var mix = key + "_mix";
				var element = new XElement(mixType, new XAttribute("name", mix), new XAttribute("a", value));
				_nodes.Add(element);
				_links.Add((image.Colour, mix + " b"));
				if (image.Alpha == null)
					element.Add(new XAttribute("fac", Format(amount)));
				else if (amount >= 1.0)
					_links.Add((image.Alpha, mix + " fac"));
				else
				{
					var weight = key + "_mix_weight";
					_nodes.Add(new XElement("math", new XAttribute("name", weight), new XAttribute("math_type", "multiply"), new XAttribute("value2", Format(amount))));
					_links.Add((image.Alpha, weight + " value1"));
					_links.Add((weight + " value", mix + " fac"));
				}
				return mix + " result";
			}

			/* The nine digits that keep a float, for coordinates far from the origin. */
			private static string Precise(params double[] values)
			{
				return string.Join(" ", values.Select(v => v.ToString("G9", CultureInfo.InvariantCulture)));
			}
		}

		private static string GraphXml(IEnumerable<XElement> nodes, IEnumerable<(string From, string To)> links)
		{
			return string.Concat(nodes.Select(n => n.ToString(SaveOptions.DisableFormatting))) +
			       string.Concat(links.Select(l => new XElement("connect", new XAttribute("from", l.From), new XAttribute("to", l.To)).ToString(SaveOptions.DisableFormatting)));
		}

		/// <summary>
		/// The gamma Raytraced applies to material colours; see ChangeDatabase.PreProcessGamma.
		/// </summary>
		private static double PreProcessGamma(Rhino.RhinoDoc doc)
		{
			if (doc == null)
				return 2.2;
			using (var lw = doc.RenderSettings.LinearWorkflow)
				return lw.PreProcessColors || lw.PreProcessTextures ? lw.PreProcessGamma : 1.0;
		}

		private static string Format(params double[] values)
		{
			return string.Join(" ", values.Select(v => ((float)v).ToString("G6", CultureInfo.InvariantCulture)));
		}

		/// <summary>
		/// A physically based material for display modes that do not render Cycles, read from the
		/// shader on Surface; see <see cref="CyclesGraphLook"/>.
		/// </summary>
		public override void SimulateMaterial(ref Material simulatedMaterial, RenderTexture.TextureGeneration tg)
		{
			base.SimulateMaterial(ref simulatedMaterial, tg);

			var look = Look();

			// The graph's colours are linear; Rhino's are what Raytraced and Change Type raise to the
			// document's gamma.
			var gamma = PreProcessGamma(DocumentAssoc);
			var baseColour = FromLinear(look.BaseColor, gamma);
			simulatedMaterial.ToPhysicallyBased();
			var pbr = simulatedMaterial.PhysicallyBased;
			pbr.BaseColor = baseColour;
			pbr.Metallic = Clamp(look.Metallic);
			pbr.Roughness = Clamp(look.Roughness);
			pbr.Alpha = Clamp(look.Alpha);
			pbr.Opacity = 1.0 - Clamp(look.Transmission);
			pbr.OpacityIOR = look.Ior;
			pbr.OpacityRoughness = Clamp(look.Roughness);
			// Rhino draws its clearcoat at a quarter, as Change Type writes it.
			pbr.Clearcoat = Clamp(4.0 * look.Coat);
			pbr.ClearcoatRoughness = Clamp(look.CoatRoughness);
			pbr.Sheen = Clamp(look.Sheen);
			pbr.Subsurface = Clamp(look.Subsurface);
			pbr.SubsurfaceScatteringColor = baseColour;
			pbr.Emission = FromLinear(EmissionParts(look.Emission).Colour, gamma);

			pbr.UseBaseColorTextureAlphaForObjectAlphaTransparencyTexture = look.BaseColorAlpha;
			if (tg != RenderTexture.TextureGeneration.Disallow)
			{
				foreach (var pair in look.Images)
				{
					var file = FoundFile(pair.Value.File, DocumentAssoc);
					if (file != null && pair.Value.Amount != 0.0)
						pbr.SetTexture(DisplayTexture(pair.Value, file), pair.Key);
				}
			}

			// Rendered mode reflects with the legacy fields.
			pbr.SynchronizeLegacyMaterial();
			simulatedMaterial.Name = Name;
		}

		/* A display texture for an image of the look, as a Physically Based material sets one up. */
		private Rhino.DocObjects.Texture DisplayTexture(CyclesGraphLook.Image image, string file)
		{
			using (var simulated = new SimulatedTexture(DocumentAssoc))
			{
				simulated.Filename = file;
				simulated.SetMappingChannelAndProjectionMode(image.Projection, image.Channel, SimulatedTexture.EnvironmentMappingModes.Automatic);
				simulated.Repeating = !image.Clamped;
				simulated.Filtered = image.Filtered;

				// The first change copies the texture out of the simulated one.
				var texture = simulated.Texture();
				texture.UvwTransform = image.Uvw;
				texture.GetAlphaBlendValues(out _, out var a0, out var a1, out var a2, out var a3);
				texture.SetAlphaBlendValues(image.Amount, a0, a1, a2, a3);
				return texture;
			}
		}

		private CyclesGraphLook Look()
		{
			var xml = Fields.TryGetValue(GraphXmlField, out string text) && !string.IsNullOrWhiteSpace(text) ? GraphToRender(text) : EmptyGraphXml;
			var graph = CyclesGraphXml.Parse(xml);
			return graph == null ? new CyclesGraphLook() : CyclesGraphLook.FromGraph(graph);
		}

		/// <summary>
		/// The strength of the simulated emission, whose colour is scaled to fit; for Raytraced, which
		/// renders a Node-Based material in a blend or decal from its simulated look.
		/// </summary>
		internal float SimulatedEmissionStrength()
		{
			return EmissionParts(Look().Emission).Strength;
		}

		/* Linear emission as a colour no channel of which is above 1, keeping its hue, and the strength scaled out. */
		private static (float[] Colour, float Strength) EmissionParts(float[] emission)
		{
			var max = Math.Max(emission[0], Math.Max(emission[1], emission[2]));
			if (!(max > 1f))
				return (emission, 1f);
			return (new[] { emission[0] / max, emission[1] / max, emission[2] / max }, max);
		}

		/* A linear colour as a Rhino colour, which Raytraced raises to gamma. */
		private static Rhino.Display.Color4f FromLinear(float[] linear, double gamma)
		{
			var exponent = gamma > 0.0 ? 1.0 / gamma : 1.0;
			float C(float c) => float.IsNaN(c) ? 0f : (float)Math.Pow(Math.Max(0f, Math.Min(1f, c)), exponent);
			return new Rhino.Display.Color4f(C(linear[0]), C(linear[1]), C(linear[2]), 1f);
		}

		private static double Clamp(double x)
		{
			return Math.Max(0.0, Math.Min(1.0, x));
		}

		public float Gamma { get; set; }

		public ShaderBody.CyclesMaterial MaterialType => ShaderBody.CyclesMaterial.CustomRenderMaterial;

		/* The name, for GetShader on the render thread, where the content may be gone. */
		private string _name = string.Empty;

		public void BakeParameters(Converters.BitmapConverter bitmapConverter, uint docsrn)
		{
			if (Fields.TryGetValue(GraphXmlField, out string xml))
				_graphXml = WithFoundFiles(xml ?? string.Empty, DocumentAssoc ?? Rhino.RhinoDoc.FromRuntimeSerialNumber(docsrn));
			_name = Name ?? string.Empty;
		}

		public string MaterialXml => _graphXml;

		/* Where a node sits in a node editor, which Cycles would report as an input it does not have. */
		private static readonly Regex g_position = new Regex("\\s+ui_position\\s*=\\s*(\"[^\"]*\"|'[^']*')", RegexOptions.Compiled);

		/* Graphs whose problems the command line has had, so each is reported once, not on every render. */
		private static readonly HashSet<string> g_reported = new HashSet<string>(StringComparer.Ordinal);

		public bool GetShader(ccl.Shader sh, bool finalize)
		{
			var xml = g_position.Replace(string.IsNullOrWhiteSpace(_graphXml) ? EmptyGraphXml : GraphToRender(_graphXml), string.Empty);
			var read = ccl.Shader.GraphFromCyclesXml(sh, xml, out var problems);

			// XML that does not parse renders as its simulated look does: the Principled BSDF of an empty graph.
			var parsed = read || ccl.Shader.GraphFromCyclesXml(sh, EmptyGraphXml, out _);

			if (!string.IsNullOrEmpty(problems))
			{
				RcCore.It.AddLogString($"Node-Based material '{_name}': {problems}");
				ReportProblems(xml, _name, problems, read);
			}
			return parsed;
		}

		private static void ReportProblems(string xml, string name, string problems, bool read)
		{
			lock (g_reported)
			{
				if (!g_reported.Add(xml))
					return;
			}

			var lines = problems.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
			Rhino.RhinoApp.InvokeOnUiThread(new Action(() =>
			{
				Rhino.RhinoApp.WriteLine(read
					? string.Format(LOC.STR("Cycles left out parts of the graph of the Node-Based material '{0}':"), name)
					: string.Format(LOC.STR("Cycles cannot read the graph of the Node-Based material '{0}', so it renders as a plain Principled BSDF:"), name));
				foreach (var line in lines)
					Rhino.RhinoApp.WriteLine("  " + line);
			}));
		}

		public ClosureSocket GetClosureSocket(ccl.Shader sh)
		{
			// The graph is built by ccycles and has no C# nodes.
			return null;
		}

		public Converters.BitmapConverter BitmapConverter { get; set; }
	}
}
