/**
Copyright 2014-2024 Robert McNeel and Associates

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
using System.Threading;

namespace RhinoCyclesCore.RenderEngines
{
	public class PreviewRenderEngine : RenderEngine
	{
		/// <summary>
		/// Construct a render engine for preview rendering
		/// </summary>
		/// <param name="createPreviewEventArgs"></param>
		/// <param name="pluginId">Id of the plugin for which the render engine is created</param>
		public PreviewRenderEngine(CreatePreviewEventArgs createPreviewEventArgs, Guid pluginId, uint docsrn) : base (pluginId, createPreviewEventArgs, false, docsrn)
		{
			State = State.Rendering;

#region create callbacks for Cycles
			CSycles.log_to_stdout(false);
#endregion
		}

		public void PreviewRendererUpdateRenderTileCallback(IntPtr sessionId, uint x, uint y, uint w, uint h, uint sample, uint depth, PassType passtype, float[] pixels, int pixlen)
		{
		}

		public void PreviewRendererWriteRenderTileCallback(IntPtr sessionId, uint x, uint y, uint w, uint h, uint sample, uint depth, PassType passtype, float[] pixels, int pixlen)
		{
	  }

		public bool Success { get; set; } = false;

		/// <summary>
		/// True when the preview handed the render device to a production render before it
		/// finished. Render it again with a new engine: the RDK doesn't ask again.
		/// </summary>
		public bool StoodDown { get; private set; } = false;

		/// <summary>
		/// Hand the render device to a production render. The RDK's timer stays paused until
		/// CreatePreview renders the preview again.
		/// </summary>
		private void StandDown()
		{
			StoodDown = true;
			PreviewEventArgs.PauseAbandonTimeout();
		}

		public int PreviewSamples { get; set; }

		/// <summary>
		/// The RDK's default preview timeout, restarted when the preview starts rendering.
		/// </summary>
		const int PreviewAbandonTimeoutMs = 20000;

		/// <summary>
		/// Renderer entry point for preview rendering
		///
		/// Also waits for a production render, which shares the render device (RH-98759).
		/// </summary>
		/// <param name="oPipe"></param>
		public static void Renderer(object oPipe)
		{
			lock (RcCore.It.PreviewRendererLock)
			{
				var cyclesEngine = (PreviewRenderEngine)oPipe;
				cyclesEngine.Success = false;

				// The RDK abandons a preview after its timeout and never asks for it again, so
				// waiting for the device doesn't count.
				cyclesEngine.PreviewEventArgs.PauseAbandonTimeout();

				bool ShouldGiveUpWaiting() => cyclesEngine.CancelRender || cyclesEngine.PreviewEventArgs.Cancel;
				if (!RcCore.It.EnterRenderDeviceGate("PreviewRenderEngine.Renderer", ShouldGiveUpWaiting))
				{
					RcCore.It.AddLogString("PreviewRenderEngine.Renderer did not get the render device, no preview");
					cyclesEngine.Dispose();
					return;
				}

				try
				{
					cyclesEngine.PreviewEventArgs.RestartAbandonTimeout(PreviewAbandonTimeoutMs);
					RenderOnRenderDevice(cyclesEngine);
				}
				finally
				{
					RcCore.It.ExitRenderDeviceGate("PreviewRenderEngine.Renderer");
				}
			}
		}

		/// <summary>
		/// The preview render itself; <see cref="Renderer"/> calls it with the render device held.
		/// </summary>
		private static void RenderOnRenderDevice(PreviewRenderEngine cyclesEngine)
		{

			var size = cyclesEngine.RenderDimension;
			cyclesEngine.PreviewSamples = Math.Max(1, RcCore.It.AllSettings.PreviewSamples);
			cyclesEngine.MaxSamples = cyclesEngine.PreviewSamples;

			#region pick a render device
			(bool isReady, Device renderDevice) = RcCore.It.IsDeviceReady(RcCore.It.AllSettings.RenderDevice);
			cyclesEngine.IsFallbackRenderDevice = !isReady;
			#endregion

			if (cyclesEngine.CancelRender)
			{
				RcCore.It.AddLogStringIfVerbose("Preview render cancelled. Exit before rendering, 1");
				cyclesEngine.Dispose();
				return;
			}

			var gpusize = TileSize(renderDevice);
			uint threads = renderDevice.IsGpu ? 0u : (uint)RcCore.It.AllSettings.Threads;

			// Always 1: a larger pixel size needs RenderWindow.SetRenderOutputRect, which
			// does not work properly for previews.
			int pixelSize = 1;

			#region set up session parameters
			var sessionParams = new SessionParameters(renderDevice)
			{
				Experimental = false,
				Samples = cyclesEngine.MaxSamples,
				TileSize = gpusize,
				Threads = threads,
				ShadingSystem = ShadingSystem.SVM,
				Background = false,
				PixelSize = pixelSize,
				UseResolutionDivider = false,
			};
			#endregion

			if (cyclesEngine.CancelRender)
			{
				RcCore.It.AddLogStringIfVerbose("Preview render cancelled. Exit before rendering, 2");
				cyclesEngine.Dispose();
				return;
			}

			// Creating a HIP session can take seconds; hand the device over before that.
			if (RcCore.It.ProductionRenderWaiting)
			{
				RcCore.It.AddLogString("PreviewRenderEngine.Renderer: standing down before the session, a render wants the device");
				cyclesEngine.StandDown();
				cyclesEngine.Dispose();
				return;
			}

			#region create session for scene
			cyclesEngine.Session = RcCore.It.CreateSession(sessionParams);
			// The native session init turns the light tree on; follow the setting like
			// the modal and viewport engines do (RH-98418).
			cyclesEngine.Session.Scene.Integrator.UseLightTree = RcCore.It.AllSettings.UseLightTree;
			cyclesEngine.CreateSimpShader();
			#endregion

			cyclesEngine.Session.AddPass(PassType.Combined);

			// main render loop
			cyclesEngine.Database.Flush();
			cyclesEngine.Session.WaitUntilLocked();
			cyclesEngine.UploadData();
			cyclesEngine.Session.Unlock();

			cyclesEngine.Session.Scene.Integrator.UseAdaptiveSampling = false;

			bool renderSuccess = true;

			cyclesEngine.Session.Reset(
				width: size.Width,
				height: size.Height,
				samples: cyclesEngine.MaxSamples,
				full_x: 0,
				full_y: 0,
				full_width: size.Width,
				full_height: size.Height,
				pixel_size: pixelSize);

			// A render asked for the device while the session was set up.
			if (RcCore.It.ProductionRenderWaiting)
			{
				RcCore.It.AddLogString("PreviewRenderEngine.Renderer: standing down before rendering, a render wants the device");
				cyclesEngine.StandDown();
				cyclesEngine.CancelRender = true;
				cyclesEngine.Finished = true;
				renderSuccess = false;
			}
			else
			{
				cyclesEngine.Session.Start();
			}

			while (!cyclesEngine.Finished)
			{
				if (!cyclesEngine.ShouldBreak)
				{
					cyclesEngine.UpdateCallback(cyclesEngine.Session.Id);

					if (cyclesEngine.RenderedSamples == -13 || cyclesEngine.HasRenderError)
					{
						cyclesEngine.Success = false;
						renderSuccess = false;
						cyclesEngine.Finished = true;
					}

					cyclesEngine.UpdatePreview();

					Thread.Sleep(50);
				}
				if (cyclesEngine.PreviewEventArgs.Cancel)
				{
					RcCore.It.AddLogStringIfVerbose("PreviewRenderEngine.Renderer: cancel signalled during rendering");
					cyclesEngine.State = State.Stopping;
					cyclesEngine.CancelRender = true;
					cyclesEngine.Finished = true;
				}
				// Hand the device to a waiting render (RH-98759), unless the preview just finished.
				// CreatePreview renders the preview again once the device is free.
				else if (!cyclesEngine.Finished && RcCore.It.ProductionRenderWaiting)
				{
					RcCore.It.AddLogString("PreviewRenderEngine.Renderer: standing down, a render wants the device");
					cyclesEngine.StandDown();
					cyclesEngine.State = State.Stopping;
					cyclesEngine.CancelRender = true;
					cyclesEngine.Finished = true;
					renderSuccess = false;
				}
			}
			if (renderSuccess)
			{
				RcCore.It.AddLogStringIfVerbose("PreviewRenderEngine.Renderer: rendering done, UpdatePreview start");
				cyclesEngine.UpdatePreview();
			}

			cyclesEngine.StopTheRenderer();

			cyclesEngine?.Database.ResetChangeQueue();

			cyclesEngine.Success = renderSuccess;

			RcCore.It.AddLogString("PreviewRenderEngine.Renderer releasing session start");
			RcCore.It.ReleaseSession(cyclesEngine.Session);
			RcCore.It.AddLogString("PreviewRenderEngine.Renderer releasing session done");

			// we're done now, so lets clean up our session.
			cyclesEngine.Dispose();
		}

		public void UpdatePreview()
		{
			RcCore.It.AddLogStringIfVerbose("UpdatePreview: entry");
			BlitPixelsToRenderWindowChannel();
			RenderWindow.Invalidate();
			PreviewEventArgs.PreviewNotifier.NotifyIntermediateUpdate(RenderWindow);
			RcCore.It.AddLogStringIfVerbose("UpdatePreview: exit");
		}

		private bool _disposed;
		public override void Dispose(bool isDisposing)
		{
			if (_disposed) return;

			base.Dispose(isDisposing);

			Database?.Dispose();
			Database = null;
			// TODO: XXXX session disposal Session?.Dispose();
			_disposed = true;
		}

	}

}
