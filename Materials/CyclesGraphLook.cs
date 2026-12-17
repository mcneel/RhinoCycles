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
using Rhino.Render;
using RhinoCyclesCore.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TextureType = Rhino.DocObjects.TextureType;
using Transform = Rhino.Geometry.Transform;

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

		/* The images the display material shows over the values above, by slot. */
		public Dictionary<TextureType, Image> Images = new Dictionary<TextureType, Image>();
		public bool BaseColorAlpha;

		internal sealed class Image
		{
			public string Node;
			public string File;
			// Negative inverts a bump.
			public double Amount = 1.0;
			public SimulatedTexture.ProjectionModes Projection = SimulatedTexture.ProjectionModes.MappingChannel;
			public int Channel = 1;
			public Transform Uvw = Transform.Identity;
			public bool Clamped;
			public bool Filtered = true;

			public Image Clone() => (Image)MemberwiseClone();
		}

		/* Set when an image is found under an input. */
		private sealed class Found
		{
			public bool Image;
		}

		private const int MaxDepth = 32;

		/// <summary>
		/// One reading of a graph: what each node gave, so a node linked into several inputs is
		/// read once, and the nodes being read, so a loop ends.
		/// </summary>
		private sealed class Walk
		{
			public readonly CyclesGraphXml Graph;
			public readonly Dictionary<string, CyclesGraphLook> Closures = new Dictionary<string, CyclesGraphLook>();
			public readonly Dictionary<(string, string), (float[] Rgb, bool Image)> Colours = new Dictionary<(string, string), (float[] Rgb, bool Image)>();
			public readonly Dictionary<(string, string), Image> Images = new Dictionary<(string, string), Image>();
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

			float[] Col(string socket) => Colour(walk, node, socket, depth, null);
			double Num(string socket) => Number(graph, node, socket);
			bool Show(TextureType type, string socket)
			{
				var image = ImageOn(walk, node, socket, depth);
				if (image != null)
					look.Images[type] = image;
				return image != null;
			}
			// Without a shown image, the estimate, with any image in it as white.
			float[] Base(string socket) => Show(TextureType.PBR_BaseColor, socket) ? Col(socket) : Colour(walk, node, socket, depth, new Found());
			// The display scales an emission image by its amount, as Rhino's emission multiplier does.
			void Emit(TextureType type, string socket, string strength)
			{
				// A strength from anything but a Value node isn't known here; the image then shows whole.
				var source = graph.Source(node, strength);
				var known = !source.HasValue || graph.NodeType(source.Value.Node) == "value";
				if (Show(type, socket) && known)
					look.Images[type].Amount *= Num(strength);
			}

			switch (graph.NodeType(node))
			{
				case "principled_bsdf":
				{
					Show(TextureType.PBR_Metallic, "metallic");
					Show(TextureType.PBR_Roughness, "roughness");
					Show(TextureType.PBR_Specular, "specular_ior_level");
					Show(TextureType.PBR_Anisotropic, "anisotropic");
					Show(TextureType.PBR_Anisotropic_Rotation, "anisotropic_rotation");
					Show(TextureType.PBR_Sheen, "sheen_weight");
					Show(TextureType.PBR_Clearcoat, "coat_weight");
					Show(TextureType.PBR_ClearcoatRoughness, "coat_roughness");
					Emit(TextureType.PBR_Emission, "emission_color", "emission_strength");
					Show(TextureType.PBR_Alpha, "alpha");
					Show(TextureType.Bump, "normal");
					Show(TextureType.PBR_ClearcoatBump, "coat_normal");
					look.BaseColor = Base("base_color");
					look.BaseColorAlpha = look.Images.TryGetValue(TextureType.PBR_BaseColor, out var baseImage) && ImageAlpha(graph, node, "alpha", depth, new HashSet<string>()) == baseImage.Node;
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
					Emit(TextureType.PBR_Emission, "color", "strength");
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
					if (first.Alpha <= 0.0 && second.Alpha > 0.0)
						return CutOut(walk, node, second, depth);
					return Blend(first, second, 1.0 - fac, fac);
				}
				case "add_closure":
				{
					var first = Input(walk, node, "closure1", depth);
					var second = Input(walk, node, "closure2", depth);
					// An unlinked closure adds nothing.
					if (first == null || second == null)
						return first ?? second ?? Black();
					var sum = Blend(first, second, 0.5, 0.5, true);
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

		/* Fac showing the surface over a transparent Closure1, with an alpha image in it as the cut-out. */
		private static CyclesGraphLook CutOut(Walk walk, string node, CyclesGraphLook surface, int depth)
		{
			var graph = walk.Graph;
			var image = ImageOn(walk, node, "fac", depth);
			var alpha = ImageAlpha(graph, node, "fac", depth, new HashSet<string>());
			var baseAlpha = alpha != null && surface.Images.TryGetValue(TextureType.PBR_BaseColor, out var baseImage) && alpha == baseImage.Node;
			// A factor linked to an image the display cuts out with, without a value of its own, is that image alone.
			var fac = (image != null || baseAlpha) && graph.Value(node, "fac") == null ? 1.0 : Clamp(Number(graph, node, "fac"));
			var look = Weighted(surface, fac);
			if (fac > 0.0 && image != null && !look.Images.ContainsKey(TextureType.PBR_Alpha))
				look.Images[TextureType.PBR_Alpha] = image;
			if (fac > 0.0 && baseAlpha)
				look.BaseColorAlpha = true;
			return look;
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
			var dark = Weighted(look, weight > 0.0 ? 1.0 : 0.0);
			dark.Alpha = weight * look.Alpha + (1.0 - weight);
			dark.BaseColor = Scale(look.BaseColor, dark.Alpha > 0.0 ? weight * look.Alpha / dark.Alpha : 0.0);
			dark.Emission = Scale(look.Emission, weight);
			if (dark.Images.TryGetValue(TextureType.PBR_Emission, out var emission))
				dark.Images[TextureType.PBR_Emission] = Weighed(emission, weight);
			return dark;
		}

		/* An image at a share of its amount, as emission from one side of a mix with something opaque. */
		private static Image Weighed(Image image, double weight)
		{
			var weighed = image.Clone();
			weighed.Amount *= weight;
			return weighed;
		}

		/// <summary>
		/// Two looks mixed at their weights, or added, which keeps their emission whole.
		/// </summary>
		private static CyclesGraphLook Blend(CyclesGraphLook a, CyclesGraphLook b, double wa, double wb, bool adding = false)
		{
			// A transparent side, such as an alpha cut-out, only takes alpha away.
			if (a.Alpha <= 0.0 && b.Alpha > 0.0)
				return Weighted(b, wb);
			if (b.Alpha <= 0.0 && a.Alpha > 0.0)
				return Weighted(a, wa);

			double L(double x, double y) => wa * x + wb * y;
			float[] C(float[] x, float[] y) => new[] { (float)L(x[0], y[0]), (float)L(x[1], y[1]), (float)L(x[2], y[2]) };

			var blend = new CyclesGraphLook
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
			};
			if (wb > wa)
				blend.MergeImages(b, a, wa);
			else
				blend.MergeImages(a, b, wb);
			// Emission adds up, so in a mix its image shows at its side's weight, as its colour does,
			// and an image on both sides at both.
			if (!adding && blend.Images.TryGetValue(TextureType.PBR_Emission, out var emission))
			{
				var (heavy, light, wh, wl) = wb > wa ? (b, a, wb, wa) : (a, b, wa, wb);
				var onHeavy = heavy.Images.TryGetValue(TextureType.PBR_Emission, out var h) ? h : null;
				var onLight = light.Images.TryGetValue(TextureType.PBR_Emission, out var l) ? l : null;
				var weighed = emission.Clone();
				weighed.Amount = onHeavy == null ? wl * onLight.Amount
					: wh * onHeavy.Amount + (onLight != null && onLight.Node == onHeavy.Node ? wl * onLight.Amount : 0.0);
				blend.Images[TextureType.PBR_Emission] = weighed;
			}
			return blend;
		}

		/* The heavier side's images, then the other's where it has weight. */
		private void MergeImages(CyclesGraphLook heavy, CyclesGraphLook light, double lightWeight)
		{
			Images = new Dictionary<TextureType, Image>(heavy.Images);
			if (lightWeight > 0.0)
			{
				foreach (var pair in light.Images)
				{
					if (!Images.ContainsKey(pair.Key))
						Images[pair.Key] = pair.Value;
				}
			}
			BaseColorAlpha = heavy.Images.ContainsKey(TextureType.PBR_BaseColor) ? heavy.BaseColorAlpha
				: Images.ContainsKey(TextureType.PBR_BaseColor) && light.BaseColorAlpha;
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
				Images = weight > 0.0 ? new Dictionary<TextureType, Image>(look.Images) : new Dictionary<TextureType, Image>(),
				BaseColorAlpha = weight > 0.0 && look.BaseColorAlpha,
			};
		}

		/// <summary>
		/// A colour input: its value, or an estimate of what the node linked into it gives. Under an
		/// image it is the input's own value, unless outer collects the image instead.
		/// </summary>
		private static float[] Colour(Walk walk, string node, string socket, int depth, Found outer)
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

				var found = new Found();
				known = (LinkedColour(walk, node, socket, from, depth, found), found.Image);
				walk.Reading.Remove(from);
				walk.Colours[(node, socket)] = known;
			}

			if (outer != null)
				outer.Image |= known.Image;
			else if (known.Image)
				return Numbers(graph.Value(node, socket) ?? Default(graph, node, socket), 3, 0.8f);
			return known.Rgb;
		}

		/// <summary>
		/// An estimate of what the node linked into a colour input gives.
		/// </summary>
		private static float[] LinkedColour(Walk walk, string node, string socket, string from, int depth, Found found)
		{
			var graph = walk.Graph;
			float[] Col(string s) => Colour(walk, from, s, depth + 1, found);

			switch (graph.NodeType(from))
			{
				case "image_texture":
				case "environment_texture":
					found.Image = true;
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
				case "invert":
				case "rhino_texture_adjustment_texture":
				{
					var under = new Found();
					var colour = Colour(walk, from, "color", depth + 1, under);
					found.Image |= under.Image;
					// An image counts as white, so only a flat colour inverts.
					if (under.Image)
						return colour;
					var fac = graph.NodeType(from) == "invert" ? Clamp(Number(graph, from, "fac")) : IsTrue(graph.Value(from, "invert")) ? 1.0 : 0.0;
					return colour.Select(c => (float)(c + fac * (1.0 - 2.0 * c))).ToArray();
				}
				case "hsv":
				case "brightness_contrast":
				case "rgb_curves":
				case "normal_map":
					return Col(graph.NodeType(from) == "rgb_curves" ? "value" : "color");
				default:
					// Procedural textures and the like: the input's own value is the best guess, else
					// grey, as the default of a linked input can be black (Curves, Hue/Saturation).
					return Numbers(graph.Value(node, socket), 3, 0.8f);
			}
		}

		/// <summary>
		/// The image linked into an input through nodes the display material can follow, with how
		/// much of it shows over the input's value; null if none is.
		/// </summary>
		private static Image ImageOn(Walk walk, string node, string socket, int depth)
		{
			// Read once, as links can rejoin; callers scale their copy.
			if (!walk.Images.TryGetValue((node, socket), out var image))
			{
				image = LinkedImage(walk, node, socket, depth);
				walk.Images[(node, socket)] = image;
			}
			return image?.Clone();
		}

		private static Image LinkedImage(Walk walk, string node, string socket, int depth)
		{
			var graph = walk.Graph;
			var source = graph.Source(node, socket);
			if (!source.HasValue || depth > MaxDepth)
				return null;

			var from = source.Value.Node;
			Image Under(string s) => ImageOn(walk, from, s, depth + 1);
			switch (graph.NodeType(from))
			{
				case "image_texture":
					return string.Equals(source.Value.Socket, "color", StringComparison.OrdinalIgnoreCase) ? ImageTexture(graph, from) : null;
				case "gamma":
				case "hsv":
				case "brightness_contrast":
					return Under("color");
				case "rgb_curves":
					return Under("value");
				// The display can't show an image inverted, so it shows none.
				case "invert":
					return Clamp(Number(graph, from, "fac")) > 0.0 ? null : Under("color");
				case "rhino_texture_adjustment_texture":
					return IsTrue(graph.Value(from, "invert")) ? null : Under("color");
				case "math":
				{
					var first = Under("value1");
					if (first != null)
						return first;
					var operation = graph.Value(from, "math_type") ?? "add";
					return operation == "subtract" || operation == "divide" ? null : Under("value2");
				}
				case "mix":
					return Mixed(walk, from, "color1", "color2", depth);
				case "mix_color":
				case "mix_float":
					return Mixed(walk, from, "a", "b", depth);
				case "bump":
				{
					// Change Type's strength, reversed.
					var image = Under("height");
					if (image != null)
					{
						var amount = Unscaled(Number(graph, from, "strength"), RcCore.It.AllSettings.BumpStrengthFactor * Shaders.RhinoFullNxt.DisplayBumpMatchFactor);
						image.Amount *= amount * (IsTrue(graph.Value(from, "invert")) ? -1.0 : 1.0);
					}
					return image;
				}
				case "normal_map":
				{
					var image = Under("color");
					if (image != null)
						image.Amount *= Unscaled(Number(graph, from, "strength"), RcCore.It.AllSettings.NormalStrengthFactor);
					return image;
				}
			}
			return null;
		}

		/* An amount up to 1 from a strength Change Type scaled by a setting, which may be 0. */
		private static double Unscaled(double strength, double factor)
		{
			return factor > 0.0 ? Math.Min(1.0, strength / factor) : strength > 0.0 ? 1.0 : 0.0;
		}

		/* A boolean as Cycles reads it: "true" in any case, or a whole number other than 0. */
		private static bool IsTrue(string value)
		{
			if (value == null)
				return false;
			var text = value.Trim();
			if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase))
				return true;
			var end = text.Length > 0 && (text[0] == '+' || text[0] == '-') ? 1 : 0;
			while (end < text.Length && char.IsDigit(text[end]))
				end++;
			return long.TryParse(text.Substring(0, end), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) && number != 0;
		}

		/* The image on one side of a mix, by that side's weight; side a's whole if both have one. */
		private static Image Mixed(Walk walk, string node, string a, string b, int depth)
		{
			var onA = ImageOn(walk, node, a, depth + 1);
			var onB = ImageOn(walk, node, b, depth + 1);
			var image = onA ?? onB;
			if (image == null)
				return null;

			// A difference, or b taken away or divided by, inverts the image, which the display can't show.
			var graph = walk.Graph;
			var blend = graph.Value(node, "blend_type") ?? graph.Value(node, "mix_type") ?? "mix";
			if (blend == "difference" || (onA == null && (blend == "subtract" || blend == "divide")))
				return null;
			if (onA != null && onB != null)
				return onA;

			// Other blends than Mix keep a whole.
			var fac = Fac(graph, node);
			image.Amount *= onB != null ? fac : blend == "mix" ? 1.0 - fac : 1.0;
			return image;
		}

		/// <summary>
		/// A mix's factor, with an image's alpha as 1, as the display applies it itself, and alpha
		/// times a number, as Change Type writes the amount, as the number.
		/// </summary>
		private static double Fac(CyclesGraphXml graph, string node)
		{
			var source = graph.Source(node, "fac");
			if (IsAlpha(graph, source))
				return 1.0;
			if (source.HasValue && graph.NodeType(source.Value.Node) == "math" && graph.Value(source.Value.Node, "math_type") == "multiply")
			{
				var multiply = source.Value.Node;
				var first = graph.Source(multiply, "value1");
				var second = graph.Source(multiply, "value2");
				if (IsAlpha(graph, first) && !second.HasValue)
					return Clamp(Number(graph, multiply, "value2"));
				if (IsAlpha(graph, second) && !first.HasValue)
					return Clamp(Number(graph, multiply, "value1"));
			}
			return Clamp(Number(graph, node, "fac"));
		}

		private static bool IsAlpha(CyclesGraphXml graph, (string Node, string Socket)? source)
		{
			return source.HasValue && graph.NodeType(source.Value.Node) == "image_texture" &&
				string.Equals(source.Value.Socket, "alpha", StringComparison.OrdinalIgnoreCase);
		}

		/* The image node whose alpha is linked into an input, directly or through math; null if none. */
		private static string ImageAlpha(CyclesGraphXml graph, string node, string socket, int depth, HashSet<string> seen)
		{
			var source = graph.Source(node, socket);
			if (!source.HasValue || depth > MaxDepth)
				return null;
			if (IsAlpha(graph, source))
				return source.Value.Node;
			// Each math node once, as links can rejoin.
			var from = source.Value.Node;
			if (graph.NodeType(from) != "math" || !seen.Add(from))
				return null;
			var first = ImageAlpha(graph, from, "value1", depth + 1, seen);
			if (first != null)
				return first;
			// An alpha taken away or divided by is inverted.
			var operation = graph.Value(from, "math_type") ?? "add";
			return operation == "subtract" || operation == "divide" ? null : ImageAlpha(graph, from, "value2", depth + 1, seen);
		}

		/// <summary>
		/// An Image Texture node's image, with the coordinates and Mapping nodes it is sampled
		/// through; null if the display can't place it like that.
		/// </summary>
		private static Image ImageTexture(CyclesGraphXml graph, string node)
		{
			var file = graph.Value(node, "filename");
			var projection = graph.Value(node, "projection");
			if (string.IsNullOrWhiteSpace(file) || (projection != null && projection != "flat"))
				return null;

			var extension = graph.Value(node, "extension");
			var image = new Image
			{
				Node = node,
				File = file,
				Clamped = extension == "black" || extension == "clamp",
				Filtered = graph.Value(node, "interpolation") != "closest",
			};

			// The image's own Mapping node first, then any it reads from.
			var vector = graph.Source(node, "vector");
			for (var i = 0; vector.HasValue && graph.NodeType(vector.Value.Node) == "mapping"; i++)
			{
				var mapping = vector.Value.Node;
				// A Normal mapping normalizes, and Cycles reads an unlinked Mapping vector as 0.
				vector = graph.Source(mapping, "vector");
				if (i >= MaxDepth || graph.Value(mapping, "mapping_type") == "normal" || !vector.HasValue)
					return null;
				image.Uvw = image.Uvw * MappingTransform(graph, mapping);
			}
			if (!vector.HasValue)
				return image;

			var output = vector.Value.Socket.ToLowerInvariant();
			switch (graph.NodeType(vector.Value.Node))
			{
				case "rhino_texture_coordinate":
				case "texture_coordinate":
					if (output == "object")
						image.Projection = SimulatedTexture.ProjectionModes.Wcs;
					else if (output == "wcsbox")
						image.Projection = SimulatedTexture.ProjectionModes.WcsBox;
					else if (output != "uv")
						return null;
					break;
				case "uvmap":
					var attribute = graph.Value(vector.Value.Node, "attribute") ?? string.Empty;
					if (attribute.StartsWith("uvmap", StringComparison.OrdinalIgnoreCase) && int.TryParse(attribute.Substring(5), out var channel) && channel > 1)
						image.Channel = channel;
					break;
				default:
					return null;
			}
			return image;
		}

		/* Rhino's texture transform for a Mapping node; the reverse of Change Type's. Cycles' R is Rz Ry Rx. */
		private static Transform MappingTransform(CyclesGraphXml graph, string node)
		{
			var location = Numbers(graph.Value(node, "location"), 3, 0f);
			var angles = Numbers(graph.Value(node, "rotation"), 3, 0f);
			var scale = Numbers(graph.Value(node, "scale"), 3, 1f);
			double cx = Math.Cos(angles[0]), sx = Math.Sin(angles[0]);
			double cy = Math.Cos(angles[1]), sy = Math.Sin(angles[1]);
			double cz = Math.Cos(angles[2]), sz = Math.Sin(angles[2]);
			var r = new[,]
			{
				{ cy * cz, sy * sx * cz - cx * sz, sy * cx * cz + sx * sz },
				{ cy * sz, sy * sx * sz + cx * cz, sy * cx * sz - sx * cz },
				{ -sy, cy * sx, cy * cx },
			};

			var m = Transform.Identity;
			switch (graph.Value(node, "mapping_type") ?? "point")
			{
				case "texture":
					// R^T (p - location) / scale.
					for (var i = 0; i < 3; i++)
					{
						for (var j = 0; j < 3; j++)
							m[i, j] = Math.Abs(scale[i]) > 1e-12 ? r[j, i] / scale[i] : 0.0;
						m[i, 3] = -(m[i, 0] * location[0] + m[i, 1] * location[1] + m[i, 2] * location[2]);
					}
					break;
				case "point":
				case "vector":
					// R (scale p), plus the location for a point.
					var point = graph.Value(node, "mapping_type") != "vector";
					for (var i = 0; i < 3; i++)
					{
						for (var j = 0; j < 3; j++)
							m[i, j] = r[i, j] * scale[j];
						m[i, 3] = point ? location[i] : 0.0;
					}
					break;
			}
			return m;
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
