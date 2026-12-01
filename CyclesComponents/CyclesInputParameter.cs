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

using System;
using System.Linq;

using GrasshopperIO;
using Grasshopper2.Data;
using Grasshopper2.Parameters;
using Grasshopper2.Parameters.Standard;
using Grasshopper2.Types.Assistant;
using Grasshopper2.Types.Colour;
using Grasshopper2.UI;
using Grasshopper2.UI.ColourPicker;
using Grasshopper2.Undo;
using Grasshopper2.Undo.Actions;
using Rhino.Geometry;

namespace CyclesComponents
{
	/// <summary>
	/// A Cycles node input that takes a value or a link from another node. Values are typed by the
	/// socket, so a colour input offers a colour picker.
	/// </summary>
	[IoId("00000000-bc4e-4a22-8890-817fa44b41a8"), Grasshopper2.Author("Lars")]
	public sealed class CyclesInputParameter : GenericParameter
	{
		#region constructors
		/* The registration instance, kept off the palette, and what Extract Data makes. */
		public CyclesInputParameter()
			: base(new Nomen("Cycles Input", "A value or link for a Cycles node input.", NodeCatalog.Chapter, "Nodes", 0, Rank.Hidden), Access.Item)
		{
			SocketType = string.Empty;
		}

		internal CyclesInputParameter(string name, string code, string info, string socketType)
			: base(new Nomen(name, info), Access.Item)
		{
			UserName = code;
			SocketType = socketType ?? string.Empty;
		}

		public CyclesInputParameter(IReader reader) : base(reader)
		{
			SocketType = reader.HasItem(nameof(SocketType)) ? reader.String(nameof(SocketType)) : string.Empty;
		}

		/// <summary>
		/// A generic input saved before this type existed, read as one of these.
		/// </summary>
		internal CyclesInputParameter(IReader reader, string socketType) : base(reader)
		{
			SocketType = socketType ?? string.Empty;
		}

		public override void Store(IWriter writer)
		{
			base.Store(writer);
			writer.String(nameof(SocketType), SocketType);
		}
		#endregion

		#region properties
		/// <summary>
		/// Cycles' type of the socket, such as "color" or "float".
		/// </summary>
		internal string SocketType { get; }

		private bool IsColour => SocketType == "color" || SocketType == "color2";

		/* The types GraphImport.ParseValue gives a socket's value. */
		private Type ValueType
		{
			get
			{
				switch (SocketType)
				{
					case "float": return typeof(double);
					case "int":
					case "uint": return typeof(int);
					case "boolean": return typeof(bool);
					case "color":
					case "color2": return typeof(Colour);
					case "point": return typeof(Point3d);
					case "vector":
					case "normal": return typeof(Vector3d);
					case "point2": return typeof(Point2d);
					default: return null;
				}
			}
		}

		/// <summary>
		/// So Set One Value and Edit read a value as the socket's type, such as "red" as a colour.
		/// None while the input holds another type, such as a number in a colour input, which the
		/// typed one cannot show.
		/// </summary>
		public override ITypeAssistant TypeAssistantWeak
		{
			get
			{
				var type = ValueType;
				if (type is null || PersistentDataWeak?.NonNullItems.Any(item => !type.IsInstanceOfType(item)) == true)
					return default;
				return TypeAssistantServer.FindByType(type);
			}
		}

		/// <summary>
		/// Shader values draw nothing. Without this the input offers a display colour, which looks
		/// like setting a colour input but leaves its value alone.
		/// </summary>
		public override bool DisplayCapable => false;
		#endregion

		#region value editor
		/// <summary>
		/// A colour picker for a colour input, as the Colour parameter has.
		/// </summary>
		public override Eto.Forms.Control CreateValueControl()
		{
			if (!IsColour)
				return base.CreateValueControl();

			var data = PersistentDataWeak;
			if (data != null && data.ItemCount > 1)
				return default;

			var current = CurrentColour(data?.NonNullItems.FirstOrDefault());

			var runtimeId = Guid.NewGuid();
			var layout = PickerLayout.Default & ~PickerLayout.AcceptRevert;
			var bounds = ColourPicker.ComputeBounds(layout);
			var picker = new ColourPickerControl(current, layout, Space.Rgb, NamedPalette.StandardCorePaletteName, false)
			{
				Width = bounds.Width,
				Height = bounds.Height
			};
			picker.ColourChanged += (sender, e) =>
			{
				AddUndoRecord(new VerbNoun("Set", "Colour"), new PersistentDataAction(this, runtimeId));
				PersistentDataWeak = Garden.ITreeFromList(new[] { (Colour)e.New });
				Expire();
				Document?.Solution.Start();
			};
			return picker;
		}

		/// <summary>
		/// The colour the input renders with: its value, a number as the grey CyclesValues writes,
		/// or the socket's default.
		/// </summary>
		private Colour CurrentColour(object value)
		{
			switch (value)
			{
				case Colour colour: return colour;
				case double grey: return Colour.FromRgbLinear(grey, grey, grey, 1f);
				case int grey: return Colour.FromRgbLinear(grey, grey, grey, 1f);
			}

			var socket = (ParentObject as CyclesNodeComponent)?.SocketOf(this);
			return (socket is null ? null : GraphImport.ParseValue(socket, socket.Default) as Colour) ?? Colour.FromRgbLinear(0.8, 0.8, 0.8, 1f);
		}
		#endregion
	}
}
