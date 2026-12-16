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

using ccl;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RhinoCyclesCore.Materials
{
	/// <summary>
	/// What a Cycles graph looks like as a physically based material, for display modes that do
	/// not render Cycles: the shader on Surface read as base colour, metallic, roughness and so
	/// on, with mixes blended. Colours are linear, as in the graph.
	/// </summary>
	internal sealed class CyclesGraphLook
	{
		public float[] BaseColor = { 0.8f, 0.8f, 0.8f };
		public double Metallic;
		public double Roughness = 0.5;
		public double Alpha = 1.0;
		public double Transmission;
		public double Ior = 1.5;
		public double Coat;
		public double CoatRoughness = 0.03;
		public double Sheen;
		public double Subsurface;
		public float[] Emission = { 0f, 0f, 0f };

		/// <summary>
		/// The image feeding the base colour, if there is one.
		/// </summary>
		public string BaseColorImage;

		private const int MaxDepth = 32;

		/// <summary>
		/// One reading of a graph: what each node gave, so a node linked into several inputs is
		/// read once, and the nodes being read, so a loop ends.
		/// </summary>
		private sealed class Walk
		{
			public readonly CyclesGraphXml Graph;
			public readonly Dictionary<string, CyclesGraphLook> Closures = new Dictionary<string, CyclesGraphLook>();
			public readonly Dictionary<(string, string), (float[] Rgb, string Image)> Colours = new Dictionary<(string, string), (float[] Rgb, string Image)>();
			public readonly HashSet<string> Reading = new HashSet<string>();

			public Walk(CyclesGraphXml graph)
			{
				Graph = graph;
			}
		}

		/// <summary>
		/// The look of the shader linked into the output's Surface.
		/// </summary>
		internal static CyclesGraphLook FromGraph(CyclesGraphXml graph)
		{
			var surface = graph.Source("output", "surface");
			return surface.HasValue ? Closure(new Walk(graph), surface.Value.Node, 0) : new CyclesGraphLook();
		}

		private static CyclesGraphLook Closure(Walk walk, string node, int depth)
		{
			if (walk.Closures.TryGetValue(node, out var known))
				return known;
			// Too deep, or a loop back to a node being read.
			if (depth > MaxDepth || !walk.Reading.Add(node))
				return new CyclesGraphLook();

			var look = ClosureOf(walk, node, depth);
			walk.Reading.Remove(node);
			walk.Closures[node] = look;
			return look;
		}

		private static CyclesGraphLook ClosureOf(Walk walk, string node, int depth)
		{
			var graph = walk.Graph;
			var look = new CyclesGraphLook();

			// Only a base colour may give the display material its image.
			float[] Base(string socket) => Colour(walk, node, socket, depth, look);
			float[] Col(string socket) => Colour(walk, node, socket, depth, null);
			double Num(string socket) => Number(graph, node, socket);

			switch (graph.NodeType(node))
			{
				case "principled_bsdf":
				{
					look.BaseColor = Base("base_color");
					look.Metallic = Num("metallic");
					look.Roughness = Num("roughness");
					look.Ior = Num("ior");
					look.Alpha = Num("alpha");
					look.Transmission = Num("transmission_weight");
					look.Coat = Num("coat_weight");
					look.CoatRoughness = Num("coat_roughness");
					look.Sheen = Num("sheen_weight");
					// Rhino's amount: Change Type and Raytraced write it as the scale at full weight,
					// while a part weight, as Blender graphs have, is the amount itself.
					var subsurfaceWeight = Clamp(Num("subsurface_weight"));
					look.Subsurface = subsurfaceWeight >= 1.0 ? Clamp(Num("subsurface_scale")) : subsurfaceWeight;
					look.Emission = Scale(Col("emission_color"), Num("emission_strength"));
					break;
				}
				case "diffuse_bsdf":
				case "translucent_bsdf":
				case "toon_bsdf":
					look.BaseColor = Base("color");
					look.Roughness = 1.0;
					break;
				case "glossy_bsdf":
				case "metallic_bsdf":
					look.BaseColor = Base("color");
					look.Metallic = 1.0;
					look.Roughness = Num("roughness");
					break;
				case "glass_bsdf":
				case "refraction_bsdf":
					look.BaseColor = Base("color");
					look.Roughness = Num("roughness");
					look.Ior = Num("IOR");
					look.Transmission = 1.0;
					break;
				case "sheen_bsdf":
					look.BaseColor = Base("color");
					look.Sheen = 1.0;
					break;
				case "subsurface_scattering":
					look.BaseColor = Base("color");
					look.Subsurface = 1.0;
					break;
				case "transparent_bsdf":
				case "holdout":
					look.Alpha = 0.0;
					break;
				case "emission":
				case "background_shader":
					look.BaseColor = new[] { 0f, 0f, 0f };
					look.Emission = Scale(Col("color"), Num("strength"));
					break;
				case "mix_closure":
				{
					var fac = Clamp(Num("fac"));
					var first = Input(walk, node, "closure1", depth);
					var second = Input(walk, node, "closure2", depth);
					// An unlinked closure is black, as Cycles renders it.
					if (first == null && second == null)
						return Black();
					if (first == null)
						return Darkened(second, fac);
					if (second == null)
						return Darkened(first, 1.0 - fac);
					return Blend(first, second, 1.0 - fac, fac);
				}
				case "add_closure":
				{
					var first = Input(walk, node, "closure1", depth);
					var second = Input(walk, node, "closure2", depth);
					// An unlinked closure adds nothing.
					if (first == null || second == null)
						return first ?? second ?? Black();
					var sum = Blend(first, second, 0.5, 0.5);
					// Closures add up, and so do their colours.
					if (first.Alpha > 0.0 && second.Alpha > 0.0)
						sum.BaseColor = new[] { Math.Min(1f, first.BaseColor[0] + second.BaseColor[0]), Math.Min(1f, first.BaseColor[1] + second.BaseColor[1]), Math.Min(1f, first.BaseColor[2] + second.BaseColor[2]) };
					sum.Emission = new[] { first.Emission[0] + second.Emission[0], first.Emission[1] + second.Emission[1], first.Emission[2] + second.Emission[2] };
					return sum;
				}
			}
			return look;
		}

		/// <summary>
		/// The look of the closure linked into an input, or null if none is.
		/// </summary>
		private static CyclesGraphLook Input(Walk walk, string node, string socket, int depth)
		{
			var source = walk.Graph.Source(node, socket);
			return source.HasValue ? Closure(walk, source.Value.Node, depth + 1) : null;
		}

		private static CyclesGraphLook Black()
		{
			return new CyclesGraphLook { BaseColor = new[] { 0f, 0f, 0f } };
		}

		/// <summary>
		/// A look mixed at a weight with an unlinked closure, which is opaque black.
		/// </summary>
		private static CyclesGraphLook Darkened(CyclesGraphLook look, double weight)
		{
			var dark = Weighted(look, 1.0);
			dark.Alpha = weight * look.Alpha + (1.0 - weight);
			dark.BaseColor = Scale(look.BaseColor, dark.Alpha > 0.0 ? weight * look.Alpha / dark.Alpha : 0.0);
			dark.Emission = Scale(look.Emission, weight);
			return dark;
		}

		private static CyclesGraphLook Blend(CyclesGraphLook a, CyclesGraphLook b, double wa, double wb)
		{
			// A transparent side, such as an alpha cut-out, only takes alpha away.
			if (a.Alpha <= 0.0 && b.Alpha > 0.0)
				return Weighted(b, wb);
			if (b.Alpha <= 0.0 && a.Alpha > 0.0)
				return Weighted(a, wa);

			double L(double x, double y) => wa * x + wb * y;
			float[] C(float[] x, float[] y) => new[] { (float)L(x[0], y[0]), (float)L(x[1], y[1]), (float)L(x[2], y[2]) };

			return new CyclesGraphLook
			{
				// A transparent side tints nothing.
				BaseColor = a.Alpha <= 0.0 ? b.BaseColor : b.Alpha <= 0.0 ? a.BaseColor : C(a.BaseColor, b.BaseColor),
				Metallic = L(a.Metallic, b.Metallic),
				Roughness = L(a.Roughness, b.Roughness),
				Alpha = L(a.Alpha, b.Alpha),
				Transmission = L(a.Transmission, b.Transmission),
				Ior = Math.Max(a.Ior, b.Ior),
				Coat = L(a.Coat, b.Coat),
				CoatRoughness = L(a.CoatRoughness, b.CoatRoughness),
				Sheen = L(a.Sheen, b.Sheen),
				Subsurface = L(a.Subsurface, b.Subsurface),
				Emission = C(a.Emission, b.Emission),
				BaseColorImage = a.BaseColorImage ?? b.BaseColorImage,
			};
		}

		/// <summary>
		/// A look at a weight in a mix with something transparent: as visible, as emissive.
		/// </summary>
		private static CyclesGraphLook Weighted(CyclesGraphLook look, double weight)
		{
			return new CyclesGraphLook
			{
				BaseColor = look.BaseColor,
				Metallic = look.Metallic,
				Roughness = look.Roughness,
				Alpha = weight * look.Alpha,
				Transmission = look.Transmission,
				Ior = look.Ior,
				Coat = look.Coat,
				CoatRoughness = look.CoatRoughness,
				Sheen = look.Sheen,
				Subsurface = look.Subsurface,
				Emission = Scale(look.Emission, weight),
				BaseColorImage = look.BaseColorImage,
			};
		}

		/// <summary>
		/// A colour input: its value, or an estimate of what the node linked into it gives. An
		/// image is noted in look, if there is one, for the display material instead.
		/// </summary>
		private static float[] Colour(Walk walk, string node, string socket, int depth, CyclesGraphLook look)
		{
			var graph = walk.Graph;
			var source = graph.Source(node, socket);
			if (!source.HasValue || depth > MaxDepth)
				return Numbers(graph.Value(node, socket) ?? Default(graph, node, socket), 3, 0.8f);

			if (!walk.Colours.TryGetValue((node, socket), out var known))
			{
				var from = source.Value.Node;
				// A loop back to a node being read gives the input's own value.
				if (!walk.Reading.Add(from))
					return Numbers(graph.Value(node, socket), 3, 0.8f);

				// Collects the image found under this input.
				var found = new CyclesGraphLook();
				known = (LinkedColour(walk, node, socket, from, depth, found), found.BaseColorImage);
				walk.Reading.Remove(from);
				walk.Colours[(node, socket)] = known;
			}

			if (look != null)
				look.BaseColorImage = look.BaseColorImage ?? known.Image;
			// Only the base colour shows its image; elsewhere an image is unknown, as a procedural is.
			else if (known.Image != null)
				return Numbers(graph.Value(node, socket) ?? Default(graph, node, socket), 3, 0.8f);
			return known.Rgb;
		}

		/// <summary>
		/// An estimate of what the node linked into a colour input gives.
		/// </summary>
		private static float[] LinkedColour(Walk walk, string node, string socket, string from, int depth, CyclesGraphLook look)
		{
			var graph = walk.Graph;
			float[] Col(string s) => Colour(walk, from, s, depth + 1, look);

			switch (graph.NodeType(from))
			{
				case "image_texture":
				case "environment_texture":
					look.BaseColorImage = look.BaseColorImage ?? graph.Value(from, "filename");
					return new[] { 1f, 1f, 1f };
				case "color":
					return Numbers(graph.Value(from, "value"), 3, 0.8f);
				case "rgb_ramp":
					return Average(Numbers(graph.Value(from, "ramp"), 0, 0.5f));
				case "checker_texture":
				case "brick_texture":
					return Mix(Col("color1"), Col("color2"), 0.5);
				case "mix":
					return Mix(Col("color1"), Col("color2"), Clamp(Number(graph, from, "fac")));
				case "mix_color":
					return Mix(Col("a"), Col("b"), Clamp(Number(graph, from, "fac")));
				case "gamma":
				{
					var gamma = Number(graph, from, "gamma");
					return Col("color").Select(c => c > 0f ? (float)Math.Pow(c, gamma) : c).ToArray();
				}
				case "hsv":
				case "invert":
				case "brightness_contrast":
				case "rgb_curves":
				case "normal_map":
				case "rhino_texture_adjustment_texture":
					return Col(graph.NodeType(from) == "rgb_curves" ? "value" : "color");
				default:
					// Procedural textures and the like: the input's own value is the best guess, else
					// grey, as the default of a linked input can be black (Curves, Hue/Saturation).
					return Numbers(graph.Value(node, socket), 3, 0.8f);
			}
		}

		/// <summary>
		/// A number input: its value, or a Value node's, else Cycles' default.
		/// </summary>
		private static double Number(CyclesGraphXml graph, string node, string socket)
		{
			var source = graph.Source(node, socket);
			if (source.HasValue && graph.NodeType(source.Value.Node) == "value")
				return Numbers(graph.Value(source.Value.Node, "value"), 1, 0f)[0];

			return Numbers(graph.Value(node, socket) ?? Default(graph, node, socket), 1, 0f)[0];
		}

		private static string Default(CyclesGraphXml graph, string node, string socket)
		{
			return ShaderNodeTypes.Find(graph.NodeType(node))?.Inputs
				.FirstOrDefault(s => string.Equals(s.Name, socket, StringComparison.OrdinalIgnoreCase))?.Default;
		}

		/// <summary>
		/// The numbers in an attribute; count 0 reads them all. Missing ones are the fallback.
		/// </summary>
		private static float[] Numbers(string text, int count, float fallback)
		{
			var tokens = (text ?? string.Empty).Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
			var numbers = new float[count > 0 ? count : tokens.Length];
			for (var i = 0; i < numbers.Length; i++)
				numbers[i] = i < tokens.Length && float.TryParse(tokens[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : fallback;
			return numbers;
		}

		private static float[] Average(float[] rgb)
		{
			var count = rgb.Length / 3;
			if (count == 0)
				return new[] { 0.5f, 0.5f, 0.5f };

			var sum = new float[3];
			for (var i = 0; i < count * 3; i++)
				sum[i % 3] += rgb[i];
			return sum.Select(s => s / count).ToArray();
		}

		private static float[] Mix(float[] a, float[] b, double t)
		{
			return new[] { (float)(a[0] + t * (b[0] - a[0])), (float)(a[1] + t * (b[1] - a[1])), (float)(a[2] + t * (b[2] - a[2])) };
		}

		private static float[] Scale(float[] c, double s)
		{
			return new[] { (float)(c[0] * s), (float)(c[1] * s), (float)(c[2] * s) };
		}

		private static double Clamp(double x)
		{
			return Math.Max(0.0, Math.Min(1.0, x));
		}
	}
}
