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
using Rhino;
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
		/// True while a preview holds <see cref="RcCore.PreviewRendererLock"/> and waits for the
		/// render device.
		/// </summary>
		static volatile bool waitingForRenderDevice = false;

		/// <summary>
		/// Renderer entry point for preview rendering
		///
		/// Also waits for a production render, which shares the render device (RH-98759). A preview
		/// made on the UI thread, such as a library thumbnail, can't be cancelled, so it gives up
		/// instead of waiting for a render.
		/// </summary>
		/// <param name="oPipe"></param>
		public static void Renderer(object oPipe)
		{
			var cyclesEngine = (PreviewRenderEngine)oPipe;
			cyclesEngine.Success = false;
			bool onUiThread = !RhinoApp.InvokeRequired;

			// The RDK abandons a preview after its timeout and never asks for it again, so waiting
			// doesn't count. Pause before taking the lock: a preview on the UI thread can hold it.
			cyclesEngine.PreviewEventArgs.PauseAbandonTimeout();

			if (!EnterPreviewRendererLock(onUiThread))
			{
				RcCore.It.AddLogString("PreviewRenderEngine.Renderer: a render has the render device, no preview on the UI thread");
				cyclesEngine.Dispose();
				return;
			}

			try
			{
				bool ShouldGiveUpWaiting() => onUiThread || cyclesEngine.CancelRender || cyclesEngine.PreviewEventArgs.Cancel;
				bool gotDevice;
				waitingForRenderDevice = !onUiThread;
				try
				{
					gotDevice = RcCore.It.EnterRenderDeviceGate("PreviewRenderEngine.Renderer", ShouldGiveUpWaiting);
				}
				finally
				{
					waitingForRenderDevice = false;
				}

				if (!gotDevice)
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
			finally
			{
				Monitor.Exit(RcCore.It.PreviewRendererLock);
			}
		}

		/// <summary>
		/// Take <see cref="RcCore.PreviewRendererLock"/>. On the UI thread, wait for a preview that is
		/// rendering, but not for one that waits for a production render.
		/// </summary>
		/// <returns>False when the UI thread gave up.</returns>
		private static bool EnterPreviewRendererLock(bool onUiThread)
		{
			if (!onUiThread)
			{
				Monitor.Enter(RcCore.It.PreviewRendererLock);
				return true;
			}

			while (!Monitor.TryEnter(RcCore.It.PreviewRendererLock, 50))
			{
				if (waitingForRenderDevice || RcCore.It.ProductionRenderWaiting) return false;
			}
			return true;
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

			if (cyclesEngine.ShouldBreak)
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

			if (cyclesEngine.ShouldBreak)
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

			if (cyclesEngine.ShouldBreak)
			{
				RcCore.It.AddLogStringIfVerbose("Preview render cancelled. Exit before rendering, 3");
				RcCore.It.ReleaseSession(cyclesEngine.Session);
				cyclesEngine.Dispose();
				return;
			}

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

			int shownSamples = 0;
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

					// Each update runs the post effects, so only update when there are new samples.
					// The final update happens after the loop.
					if (!cyclesEngine.Finished && cyclesEngine.RenderedSamples > shownSamples)
					{
						shownSamples = cyclesEngine.RenderedSamples;
						cyclesEngine.UpdatePreview();
					}

					Thread.Sleep(50);
				}
				if (cyclesEngine.PreviewEventArgs.Cancel)
				{
					RcCore.It.AddLogStringIfVerbose("PreviewRenderEngine.Renderer: cancel signalled during rendering");
					cyclesEngine.State = State.Stopping;
					cyclesEngine.CancelRender = true;
					cyclesEngine.Finished = true;
					// The RDK discards a cancelled preview, so skip the final update and bitmap.
					renderSuccess = false;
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
