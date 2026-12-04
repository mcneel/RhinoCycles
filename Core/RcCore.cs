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
using Rhino.Runtime;
using Rhino.UI;
using RhinoCyclesCore.Settings;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RhinoCyclesCore.Core
{
	public sealed class RcCore
	{

		#region helper functions to get relative path between two paths
		public static string GetRelativePath(string fromPath, string toPath)
		{
			bool hit = false;
			int l = 1;
			// find length of common path.
			if (toPath.StartsWith(fromPath))
			{
				hit = true;
				l = fromPath.Length + 1;
			} else {
				while (!hit)
				{
					if (l > fromPath.Length) break;

					string ss = fromPath.Substring(0, l);
					if (!toPath.StartsWith(ss))
					{
						hit = true;
						break;
					}
					l++;
				}
			}

			if (!hit) throw new ArgumentException("Paths must have common start");

			// we found a hit, now determine the relative jump
			string remainder = fromPath.Substring(l - 1);
			string toremainder = toPath.Substring(l - 1);
			var sp = remainder.Split(Path.DirectorySeparatorChar);
			List<string> relp = new List<string>(sp);
			relp = relp.FindAll(x => x.Length > 0);
			for(int i = 0; i < relp.Count; i++)
			{
				relp[i] = "..";
			}

			// add the path of the remainder in toPath
			relp.Add(toremainder);

			// combine into final relative path.
			var relpstr = System.IO.Path.Combine(relp.ToArray());
			// add a dot if string starts with a directory separator
			if (relpstr.StartsWith(System.IO.Path.DirectorySeparatorChar.ToString())) relpstr = "." + relpstr;

			return relpstr;
		}

		#endregion


		public void InitializeResourceManager()
		{
			Properties.Resources.Culture = CultureInfo.InvariantCulture;
		}

		public void TriggerInitialisationCompleted(object sender)
		{
			InitialisationCompleted?.Invoke(sender, EventArgs.Empty);
		}

		/// <summary>
		/// Event signalling that CCSycles initialisation has been completed.
		/// </summary>
		public event EventHandler InitialisationCompleted;
		/// <summary>
		/// Flag to keep track of CSycles initialisation
		/// </summary>
		public bool Initialised { get; set; }

		/// <summary>
		/// Set to true when CSycles initialisation threw (e.g. ccycles or one of
		/// its native dependencies could not be loaded). When set, Cycles is
		/// unavailable but the host process has not been aborted. See RH-96737.
		/// </summary>
		public bool InitialisationFailed { get; set; }

		/// <summary>
		/// Event triggred when a rendering device is ready.
		/// </summary>
		public event EventHandler DeviceKernelReady;

		/// <summary>
		/// Flag to tell us when Rhino has completed its initialisation.
		/// </summary>
		public bool AppInitialised { get; set; }

		/// <summary>
		/// Get the path used to look up .cubins (absolute)
		/// </summary>
		public string KernelPath { get; set; }

		/// <summary>
		/// Get the path where runtime created data like compiled kernels and BVH caches are stored.
		/// </summary>
		public string DataUserPath { get; set; }

		public string GpuCompilePath => Path.Combine(DataUserPath, "gpus");

		/// <summary>
		/// Where DumpMaterialShaderGraph / DumpEnvironmentShaderGraph write their .dot files.
		/// </summary>
		public string ShaderGraphPath => Path.Combine(DataUserPath, "shadergraphs");

		/// <summary>
		/// Get the path used to look up .cubins (relative)
		/// </summary>
		public string KernelPathRelative { get; set; }

		public string PluginPath { get; set; }

		public string AppPath { get; set; }

		public ApplicationAndDocumentSettings AllSettings { get; }

		private RcCore() {
			AppInitialised = false;
			if(AllSettings == null)
				AllSettings = new ApplicationAndDocumentSettings();
		}

		/// <summary>
		/// The one RcCore instance
		/// </summary>
		public static RcCore It { get; } = new RcCore();

		public static void OutputDebugString(string msg)
		{
#if OUTPUTDEBUGSTRINGS
			RhinoApp.OutputDebugString(msg);
#endif
		}

		ConcurrentDictionary<IntPtr, Session> sessions = new ConcurrentDictionary<IntPtr, Session>();
		/// <summary>
		/// Shut down Cycles on all levels. Wait for all active session to complete.
		/// </summary>
		public void Shutdown() {
			AddLogStringIfVerbose("Shutdown entry");

			// Make render device gate waiters give up rather than block shutdown.
			shuttingDown = true;

			AddLogStringIfVerbose("Shutdown: release active sessions start");
			ReleaseActiveSessions();
			AddLogStringIfVerbose("Shutdown: release active sessions done");
			int count;
			int timer = 0;
			if(checkGpuKernelCompilationCompletedThread!=null) {
				stopCheckingForGpuKernelCompileFinished = true;
				try
				{
					checkGpuKernelCompilationCompletedThread.Join();
				}
				finally {
					checkGpuKernelCompilationCompletedThread = null;
				}
			}
			if(kernelCompilerThread!=null)
			{
				try
				{
					kernelCompilerThread.Join(500);
				}
				finally {
					kernelCompilerThread = null;
				}
			}
			while((count = sessions.Count) > 0 ) {
				if(timer%50==0)
					AddLogString($"Number of sessions we wait for {count}\n");
				Thread.Sleep(10);
				timer++;
			}
			AddLogString($"All sessions cleaned up\n");
			gpuDevicesReadiness.Clear();
			RcCore.It.AddLogStringIfVerbose("Shutting Cycles down\n");
			CSycles.shutdown();
			RcCore.It.AddLogStringIfVerbose("Cycles shutdown complete\n");
			AddLogStringIfVerbose("Shutdown: clearing log queues start");
			ClearLogQueues();
			AddLogStringIfVerbose("Shutdown: clear log queues done");
			// Last thing written, and it has to be written while the writer is still open:
			// RhinoCyclesReport reads this line to tell a clean exit from a crash.
			RcCore.It.AddLogStringIfVerbose("Shutdown exit\n");
			StopLogFlusher();
			CloseLogFile();
		}

		ConcurrentDictionary<IntPtr, Session> active_sessions = new ConcurrentDictionary<IntPtr, Session>();

		/// <summary>
		/// Create a ccl.Session
		/// </summary>
		/// <param name="sessionParameters"></param>
		/// <returns></returns>
		public Session CreateSession(SessionParameters sessionParameters)
		{
			Session session;
			lock (createSessionLock)
			{
				var device = sessionParameters.Device;
				if (device.IsHip || (device.IsMulti && device.Subdevices.Any(d => d.IsHip)))
				{
					// HIP device creation sometimes never returns (hipStreamCreateWithFlags);
					// after the timeout, use the CPU for the rest of the Rhino session.
					var create = Task.Run(() => new Session(sessionParameters));
					if (create.Wait(HipSessionTimeout))
					{
						session = create.Result;
					}
					else
					{
						hungDevices[device.Id] = true;
						create.ContinueWith(late => late.Result.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
						AddLogString($"Creating a session on {device.NiceName} did not finish in {HipSessionTimeout.TotalSeconds} s, rendering on the CPU\n");
						RhinoApp.WriteLine(string.Format(LOC.STR("{0} did not respond. Cycles renders on the CPU until Rhino is restarted."), device.NiceName));
						sessionParameters.Device = Device.Default;
						session = new Session(sessionParameters);
					}
				}
				else
				{
					session = new Session(sessionParameters);
				}
			}
			AddLogString($"Created session {session.Id} on {sessionParameters.Device.NiceName} ({sessionParameters.Device.Type}).\n");

			active_sessions[session.Id] = session;

			return session;
		}

		readonly object createSessionLock = new object();
		static readonly TimeSpan HipSessionTimeout = TimeSpan.FromSeconds(20);
		/// <summary>
		/// Devices that did not finish creating a session. Sessions for them go to the CPU.
		/// </summary>
		readonly ConcurrentDictionary<uint, bool> hungDevices = new ConcurrentDictionary<uint, bool>();

		public bool IsDeviceHung(Device device) =>
			hungDevices.ContainsKey(device.Id) || (device.IsMulti && device.Subdevices.Any(d => hungDevices.ContainsKey(d.Id)));

		public void ReleaseSession(Session session)
		{
			AddLogStringIfVerbose("ReleaseSession: entry");
			if (session != null)
			{
				// Two threads can release one session: the first disposes it, the second
				// waits here until that is done. It stays listed until it is gone, so
				// Shutdown waits for it too. A new session can get the id of a destroyed
				// one, so match the object, not just the id.
				lock (session)
				{
					if (IsSessionActive(session))
					{
						AddLogStringIfVerbose($"ReleaseSession: cancel session {session.Id} start");
						session.QuickCancel();
						AddLogStringIfVerbose($"ReleaseSession: cancel session {session.Id} done");
						AddLogStringIfVerbose($"ReleaseSession: dispose session {session.Id} start");
						session.Dispose();
						AddLogStringIfVerbose($"ReleaseSession: dispose session {session.Id} done");
						((ICollection<KeyValuePair<IntPtr, Session>>)active_sessions).Remove(new KeyValuePair<IntPtr, Session>(session.Id, session));
					}
				}
			}
			AddLogStringIfVerbose("ReleaseSession: exit");
		}

		/// <summary>
		/// True until <see cref="ReleaseSession"/> has destroyed the session. Check it while holding
		/// lock(session) to use the session safely.
		/// </summary>
		public bool IsSessionActive(Session session) =>
			session != null && active_sessions.TryGetValue(session.Id, out var listed) && ReferenceEquals(listed, session);

		public void ReleaseActiveSessions()
		{
			AddLogStringIfVerbose("ReleaseActiveSessions: entry");
			AddLogStringIfVerbose($"ReleaseActiveSessions: number of sessions active before releasing: {active_sessions.Values.Count}");
			WaitUntilLockedThenUnlockPreviewRendererLock();
			var sessions = active_sessions.Values.ToList();
			foreach (var session in sessions)
			{
				ReleaseSession(session);
			}
			AddLogStringIfVerbose("ReleaseActiveSessions: exit");
		}

		/// <summary>
		/// Check if given device is ready to be used for rendering. If it is the
		/// returned tuple will have isDeviceReady set to true and actualDevice is
		/// the device checked.
		///
		/// If it is not ready isDeviceReady will be set to false and the
		/// actualDevice will be set to the default device (Cpu).
		/// </summary>
		/// <param name="device">Device to check for readiness</param>
		/// <returns>Tuple with isDeviceReady set to true and device in actualDevice
		/// if device is ready.
		///
		/// Otherwise isDeviceReady will be false and actualDevice Device.Default.
		/// </returns>
		public (bool isDeviceReady, Device actualDevice) IsDeviceReady(Device device) {
			if (IsDeviceHung(device)) return (false, Device.Default);
			if (device.Type != DeviceType.Multi)
			{
				lock (accessGpuKernelDevicesReadiness)
				{
					var devReadiness = gpuDevicesReadiness.Find(
						d =>
							d.DeviceAndPath.Device.Equals(device)
					);
					if (devReadiness.IsReady) return (true, device);
				}
			}
			else
			{
				lock (accessGpuKernelDevicesReadiness)
				{
					bool allSubdevicesReady =
						!(from devreadiness in gpuDevicesReadiness
						where device.Subdevices.Contains(devreadiness.DeviceAndPath.Device)
						select devreadiness.IsReady).Any(b => b == false);
					if (allSubdevicesReady) return (true, device);
				}
			}
			return (false, Device.Default);
		}

		/// <summary>
		/// The main OpenCL compiler thread.
		/// </summary>
		Thread kernelCompilerThread = null;
		/// <summary>
		/// Thread that will check if compiles have finished.
		/// </summary>
		Thread checkGpuKernelCompilationCompletedThread = null;
		/// <summary>
		/// Start the process to initialize OpenCL for Cycles in a separate thread.
		/// Before starting the process create a list of all OpenCL devices and
		/// initialize their readiness state to false.
		/// </summary>
		public void InitialiseGpuKernels()
		{
			InitialiseGpuDeviceReadinessList();

			DeviceKernelReady?.Invoke(this, EventArgs.Empty);

			kernelCompilerThread = new Thread(StartCompileGpuKernels);
			kernelCompilerThread.Start();

			checkGpuKernelCompilationCompletedThread = new Thread(CheckGpuKernelCompileFinished);
			checkGpuKernelCompilationCompletedThread.Start();
		}

		private void InitialiseGpuDeviceReadinessList()
		{
			gpuDevicesReadiness.Clear();

			foreach(Device device in Device.Devices)
			{
				gpuDevicesReadiness.Add((new (device, GenerateGpuDeviceInfo(device)), device.IsCpu));
			}
		}

		/// <summary>
		/// Lock to be used for protecting preview render engine usage
		/// </summary>
		public readonly object PreviewRendererLock = new object();
		public void WaitUntilLockedThenUnlockPreviewRendererLock()
		{
			lock(PreviewRendererLock)
			{
				It.AddLogStringIfVerbose("WaitUntilLockedThenUnlockPreviewRenderer: locked");
			}
		}

		/// <summary>
		/// One render engine at a time on the render device: a production render and previews
		/// driving the GPU at once make kernel launches fail (RH-98759). Previews also take
		/// turns among themselves through <see cref="PreviewRendererLock"/>.
		/// </summary>
		private readonly object renderDeviceGate = new object();
		/// <summary>
		/// Set by <see cref="Shutdown"/> so render device gate waiters give up.
		/// </summary>
		private volatile bool shuttingDown = false;
		/// <summary>
		/// Production renders queued for the render device; previews stand aside while above zero.
		/// </summary>
		private int productionRendersWaiting = 0;

		/// <summary>
		/// True while a production render is queued. A running preview polls this and stops;
		/// it is rendered again later.
		/// </summary>
		public bool ProductionRenderWaiting => Volatile.Read(ref productionRendersWaiting) > 0;

		/// <summary>
		/// Take exclusive use of the render device, waiting for its holder. Pair every
		/// successful call with <see cref="ExitRenderDeviceGate"/> on the same thread.
		/// </summary>
		/// <param name="who">Caller name, for the log.</param>
		/// <param name="shouldAbort">Polled while waiting; true gives up. May be null.</param>
		/// <param name="isProductionRender">True for a user render, which goes ahead of queued previews.</param>
		/// <param name="onWaitStart">Called once if the device is not free straight away.</param>
		/// <returns>False when the wait was abandoned; do not render then.</returns>
		public bool EnterRenderDeviceGate(string who, Func<bool> shouldAbort, bool isProductionRender = false, Action onWaitStart = null)
		{
			if (isProductionRender) Interlocked.Increment(ref productionRendersWaiting);
			try
			{
				bool waited = false;
				while (true)
				{
					// Opening a document can queue a minute of previews; let a waiting
					// production render go first rather than wait them all out.
					bool standAside = !isProductionRender && Volatile.Read(ref productionRendersWaiting) > 0;
					if (!standAside && Monitor.TryEnter(renderDeviceGate, 50)) break;
					if (standAside) Thread.Sleep(50);

					if (shuttingDown || (shouldAbort?.Invoke() ?? false))
					{
						AddLogString(String.Format("EnterRenderDeviceGate: {0} gave up waiting for the render device", who));
						return false;
					}
					if (!waited)
					{
						AddLogString(String.Format("EnterRenderDeviceGate: {0} waiting for the render device", who));
						waited = true;
						onWaitStart?.Invoke();
					}
				}
			}
			finally
			{
				if (isProductionRender) Interlocked.Decrement(ref productionRendersWaiting);
			}
			AddLogStringIfVerbose(String.Format("EnterRenderDeviceGate: {0} has the render device", who));
			return true;
		}

		/// <summary>
		/// Release the render device taken with <see cref="EnterRenderDeviceGate"/>.
		/// </summary>
		public void ExitRenderDeviceGate(string who)
		{
			AddLogStringIfVerbose(String.Format("ExitRenderDeviceGate: {0} released the render device", who));
			Monitor.Exit(renderDeviceGate);
		}

		/// <summary>
		/// lock object for access to gpuDevicesReadiness
		/// </summary>
		private readonly object accessGpuKernelDevicesReadiness = new object();
		/// <summary>
		/// List holding OpenCL devices and their readiness state.
		/// </summary>
		List<(DeviceAndPath DeviceAndPath, bool IsReady)> gpuDevicesReadiness = new List<(DeviceAndPath, bool)>();
		/// <summary>
		/// List of SHA256 hashes created from device.Name + driver date + rhino app version.
		/// The names are used to create a file with that name when the OpenCL compilation
		/// has finished successfully.
		/// </summary>
		List<string> deviceFileNames = new List<string>();
		/// <summary>
		/// available devices on the system. needed mostly for driver date
		/// </summary>
		List<(string DeviceName, string DriverDate)> availableGpuDevices = (from devinfo in DisplayDeviceInfo.GpuDeviceInfos() select (DeviceName: devinfo.Name, DriverDate: devinfo.DriverDateAsString)).ToList();
		bool stopCheckingForGpuKernelCompileFinished = false;
		public void CheckGpuKernelCompileFinished()
		{
			if(gpuDevicesReadiness.Count == 0) return;

			do
			{
				Thread.Sleep(100);
				for (int idx = 0; idx < gpuDevicesReadiness.Count; idx++)
				{
					(DeviceAndPath device, bool isReady) = gpuDevicesReadiness[idx];

					// first handle non-multi devices
					if (!device.Device.IsMulti && File.Exists(path: device.Path) && !isReady)
					{
						lock (accessGpuKernelDevicesReadiness)
						{
							gpuDevicesReadiness[idx] = (device, true);
							DeviceKernelReady?.Invoke(this, EventArgs.Empty);
						}
						if(HostUtils.RunningOnWindows && It.AllSettings.RenderDevice.Equals(device.Device))
						{
							ToggleViewportsRunningRealtime();
						}
					}
					// then handle multi device
					if(device.Device.IsMulti && !isReady) {
						bool allSubdevicesReady =
							!(from devreadiness in gpuDevicesReadiness
							where device.Device.Subdevices.Contains(devreadiness.DeviceAndPath.Device)
							select devreadiness.IsReady).Any(b => b == false);

						if(allSubdevicesReady)
						{
							lock (accessGpuKernelDevicesReadiness)
							{
								gpuDevicesReadiness[idx] = (device, true);
								DeviceKernelReady?.Invoke(this, EventArgs.Empty);
							}
						}
					}
				}
				bool ready = true;
				lock (accessGpuKernelDevicesReadiness)
				{
					ready = gpuDevicesReadiness.Aggregate(true, (state, next) => state && next.IsReady);
				}
				if (ready)
				{
					break;
				}
			}
			while (!stopCheckingForGpuKernelCompileFinished);
		}

		private static void ToggleViewportsRunningRealtime()
		{
			var dmwire = Rhino.Display.DisplayModeDescription.FindByName("Wireframe");
			var dmray = Rhino.Display.DisplayModeDescription.FindByName("Raytraced");
			foreach (RhinoDoc doc in RhinoDoc.OpenDocuments())
			{
				if (doc.Views.ActiveView == null) continue;

				string activeViewName = doc.Views.ActiveView.ActiveViewport.Name;
				foreach (var view in doc.Views)
				{
					if (view.RealtimeDisplayMode != null && view.RealtimeDisplayMode.HudProductName().Contains("Cycles"))
					{
						RhinoApp.InvokeOnUiThread(() =>
						{
							_ = RhinoApp.RunScript($"_SetActiveViewport \"{view.ActiveViewport.Name}\"", false);
							_ = RhinoApp.RunScript("_SetDisplayMode _Wireframe", false);
							_ = RhinoApp.RunScript("_SetDisplayMode _Raytraced", false);
						}, new object[]{ });
					}
				}
				_ = RhinoApp.RunScript($"_SetActiveViewport \"{activeViewName}\"", false);
			}
		}

		/// <summary>
		/// Keep the CUDA compile cache on a local path by setting CUDA_CACHE_PATH.
		/// The default location is %APPDATA%\NVIDIA\ComputeCache. If folder redirection
		/// is used to point at a UNC share the cache doesn't work, so shaders get built
		/// on every render. Only set when CUDA_CACHE_PATH hasn't been configured.
		/// Must run before CUDA is initialised.
		/// </summary>
		public void EnsureLocalCudaCachePath()
		{
			if (!HostUtils.RunningOnWindows)
				return;

			if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CUDA_CACHE_PATH")))
				return;

			try
			{
				string localProfile = Rhino.ApplicationSettings.FileSettings.LocalProfileDataFolder;
				if (string.IsNullOrEmpty(localProfile))
				{
					AddLogString("Could not determine local profile folder; leaving CUDA_CACHE_PATH unset.");
					return;
				}

				string kernelCache = Path.Combine(localProfile, "RhinoCycles", "KernelCache");
				Directory.CreateDirectory(kernelCache);
				Environment.SetEnvironmentVariable("CUDA_CACHE_PATH", kernelCache);
				AddLogString($"Set CUDA_CACHE_PATH to local path {kernelCache}");
			}
			catch (Exception e)
			{
				AddLogString($"Failed to set a local CUDA_CACHE_PATH: {e.Message}");
			}
		}

		private void EnsureGpuCompilePath()
		{
			if(!Directory.Exists(path: GpuCompilePath))
			{
				Directory.CreateDirectory(path: GpuCompilePath);
			}
		}

		private void PurgeStaleCompileFiles()
		{
			foreach (string ext in new string[] { "*.compiling", "*.task" })
			{
				var foundFiles = Directory.EnumerateFiles(path: GpuCompilePath, ext);
				foreach (string fileName in foundFiles)
				{
					TimeSpan span = DateTime.Now - File.GetLastWriteTime(fileName);
					if (span.TotalMinutes > 30)
					{
						try
						{
							File.Delete(fileName);
						}
						finally { }
					}
				}
			}
		}

		private string GenerateGpuDeviceInfo(Device device)
		{
			var info = "";
			foreach (var gpudev in availableGpuDevices)
			{
				if (gpudev.DeviceName.Contains(device.NiceName) || device.NiceName.Contains(gpudev.DeviceName))
				{
					// Keyed on device.Name (Cycles' id string), not NiceName: a display-name change must not force a recompile.
					using (SHA256 sha = SHA256.Create())
					{
						var hash = sha.ComputeHash(
							buffer: Encoding.UTF8.GetBytes(s: $"{device.Name}{gpudev.DriverDate}{RhinoApp.Version}")
						);

						info = Path.Combine(
							GpuCompilePath,
							string.Concat(values: hash.Select(b => b.ToString(format: "x2"))));
						break;
					}
				}
			}
			if(string.IsNullOrEmpty(info))
			{
					using (SHA256 sha = SHA256.Create())
					{
						var hash = sha.ComputeHash(
							buffer: Encoding.UTF8.GetBytes($"{device.Name}{RhinoApp.Version}")
						);

						info = Path.Combine(
							GpuCompilePath,
							string.Concat(values: hash.Select(b => b.ToString(format: "x2")))
						);
					}
			}

			return info;
		}

		Random rng = new Random();
		/// <summary>
		/// Write GPU data to file to use in RhinoCyclesKernelCompile
		/// For given device list.
		/// </summary>
		/// <returns>Return path to file</returns>
		private string WriteGpuDevicesFile(List<Device> devices)
		{
			string gpuTaskFileName;
			using(SHA256 gpuTaskFileSha = SHA256.Create())
			{
				var hash = gpuTaskFileSha.ComputeHash(
					buffer: Encoding.UTF8.GetBytes($"{DateTime.UtcNow} {rng.NextDouble()}" )
				);
				gpuTaskFileName = Path.Combine(
					GpuCompilePath,
					string.Concat(values: hash.Select(b => b.ToString(format: "x2"))) + ".task"
				);
			}

			using (TextWriter tw = new StreamWriter(
						path: gpuTaskFileName,
						append: false,
						encoding: Encoding.UTF8))
			{
				foreach (Device device in devices)
				{
					var info = GenerateGpuDeviceInfo(device: device);
					tw.WriteLine($"{device.Id} || {info}");
				}
				tw.Close();
			}

			return gpuTaskFileName;
		}

		public string CompileLogStdOut { get; set; } = Localization.LocalizeString("Not started", 81);
		public string CompileLogStdErr { get; set; } = "";

		public bool CompileProcessFinished { get; set; } = false;
		public bool CompileProcessError { get; set; } = false;

		public DateTime CompileStartTime { get; set; } = DateTime.MinValue;
		public DateTime CompileEndTime { get; set; } = DateTime.MinValue;

		// Lines the kernel compiler tags with the device they belong to:
		// [gpu <id>|<gpu name>|<backend>] <message>
		private static readonly Regex GpuTaggedLine = new Regex(@"^\[gpu (?<id>\d+)\|(?<name>[^|\]]+)\|(?<backend>[^\]]+)\]\s?(?<msg>.*)$", RegexOptions.Compiled);
		// Third party chatter like "[OpenColorIO Info]: ..." arrives on stderr but isn't an error, nor
		// are Cycles' own warnings, e.g. "00:00.02 | WARNING: HIPEW initialization failed" without AMD drivers.
		private static readonly Regex InformationalLine = new Regex(@"^(\[[^\]]*\b(Info|Warning)\]|[\d:.]+ \| WARNING:)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

		private static List<string> SplitLogLines(string log)
		{
			if (string.IsNullOrWhiteSpace(log)) return new List<string>();
			return (
				from l in log.Split('\n')
				let trimmed = l.TrimEnd('\r').TrimEnd()
				where trimmed.Trim().Length > 0
				select trimmed
			).ToList();
		}

		/// <summary>
		/// Collapse repeats into a single line with an "(xN)" suffix.
		/// </summary>
		private static List<string> DedupeLines(IEnumerable<string> lines)
		{
			List<string> order = new List<string>();
			Dictionary<string, int> counts = new Dictionary<string, int>();
			foreach (string line in lines)
			{
				if (counts.ContainsKey(line)) counts[line]++;
				else { counts[line] = 1; order.Add(line); }
			}
			return (from line in order select counts[line] > 1 ? $"{line} (x{counts[line]})" : line).ToList();
		}

		/// <summary>
		/// What a locally built Cycles lacks for this machine's GPUs, from the notes
		/// build_cycles.ps1 leaves beside ccycles.dll. Published payloads carry none.
		/// </summary>
		private static void AppendBuildNotes(StringBuilder sb)
		{
			List<string> notes;
			try
			{
				string path = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "ccycles_build_notes.txt");
				if (!File.Exists(path)) return;
				notes = SplitLogLines(File.ReadAllText(path));
			}
			catch (Exception) { return; }
			if (notes.Count == 0) return;

			sb.AppendLine("--- This Cycles build ---");
			foreach (string line in notes) sb.AppendLine($"  {line}");
			sb.AppendLine();
		}

		/// <summary>
		/// A backend that came up with no devices for a reason the user can fix, such as an NVIDIA
		/// driver too old for OptiX. Not a failure, so it never shows in the error log. RH-98331.
		/// </summary>
		private static void AppendDeviceNotes(StringBuilder sb)
		{
			string optix = Utilities.OptixUnavailableNote;
			if (optix.Length == 0) return;

			sb.AppendLine("--- OptiX ---");
			sb.AppendLine($"  {optix}");
			sb.AppendLine();
		}

		/// <summary>
		/// Compile log grouped one GPU at a time, with errors collected at the end.
		/// </summary>
		public string GetFormattedCompileLog()
		{
			SetCompileLog();

			StringBuilder sb = new StringBuilder();
			AppendBuildNotes(sb);
			AppendDeviceNotes(sb);

			if (CompileStartTime.Equals(DateTime.MinValue))
			{
				sb.Append(Localization.LocalizeString("Kernel compilation not started", 86));
				return sb.ToString();
			}

			List<string> general = new List<string>();
			List<string> gpuOrder = new List<string>();
			// gpu name -> backend name -> log lines, both in first seen order
			Dictionary<string, List<string>> backendOrder = new Dictionary<string, List<string>>();
			Dictionary<string, Dictionary<string, List<string>>> gpuLines = new Dictionary<string, Dictionary<string, List<string>>>();

			foreach (string line in SplitLogLines(CompileLogStdOut))
			{
				Match m = GpuTaggedLine.Match(line);
				if (!m.Success)
				{
					general.Add(line);
					continue;
				}

				string gpu = m.Groups["name"].Value;
				string backend = m.Groups["backend"].Value;
				if (!gpuLines.TryGetValue(gpu, out Dictionary<string, List<string>> backends))
				{
					backends = new Dictionary<string, List<string>>();
					gpuLines[gpu] = backends;
					backendOrder[gpu] = new List<string>();
					gpuOrder.Add(gpu);
				}
				if (!backends.TryGetValue(backend, out List<string> lines))
				{
					lines = new List<string>();
					backends[backend] = lines;
					backendOrder[gpu].Add(backend);
				}
				lines.Add(m.Groups["msg"].Value);
			}

			List<string> stdErrLines = SplitLogLines(CompileLogStdErr);
			general.AddRange(DedupeLines(from l in stdErrLines where InformationalLine.IsMatch(l) select l));
			List<string> errors = DedupeLines(from l in stdErrLines where !InformationalLine.IsMatch(l) select l);

			sb.AppendLine(Localization.LocalizeString("COMPILER OUTPUT", 82));
			sb.AppendLine($"{Localization.LocalizeString("Compile start time", 84)}: {CompileStartTime}");
			if (CompileEndTime.Equals(DateTime.MinValue))
			{
				sb.AppendLine($"{Localization.LocalizeString("Compile end time  ", 85)}: still running ({(DateTime.Now - CompileStartTime):hh\\:mm\\:ss})");
			}
			else
			{
				sb.AppendLine($"{Localization.LocalizeString("Compile end time  ", 85)}: {CompileEndTime} ({(CompileEndTime - CompileStartTime):hh\\:mm\\:ss})");
			}

			if (general.Count > 0)
			{
				sb.AppendLine();
				sb.AppendLine("--- Setup ---");
				foreach (string line in DedupeLines(general)) sb.AppendLine($"  {line}");
			}

			foreach (string gpu in gpuOrder)
			{
				sb.AppendLine();
				sb.AppendLine($"--- {gpu} ---");
				foreach (string backend in backendOrder[gpu])
				{
					sb.AppendLine($"  {backend}");
					foreach (string line in gpuLines[gpu][backend]) sb.AppendLine($"    {line}");
				}
			}

			sb.AppendLine();
			sb.AppendLine($"--- {Localization.LocalizeString("Error log", 83)} ---");
			if (errors.Count == 0)
			{
				sb.AppendLine($"  {Localization.LocalizeString("No errors.", 88)}");
			}
			else
			{
				foreach (string line in errors) sb.AppendLine($"  {line}");
			}

			return sb.ToString();
		}

		/// <summary>
		/// Set up the ProcessStartInfo instance used for
		/// running the kernel compiler in a separate process
		/// </summary>
		/// <param name="compileTaskFile"></param>
		/// <returns></returns>
		private ProcessStartInfo SetupProcessStartInfo(string compileTaskFile)
		{
			AddLogString("RcCore SetupProcessStartInfo entry");
			Assembly assembly = Assembly.GetExecutingAssembly();
			string assemblyDirectory = Path.GetDirectoryName(path: assembly.Location);
			AddLogString($"RcCore SetupProcessStartInfo {assembly.Location}");
			string programToRun = Path.Combine(assemblyDirectory, "RhinoCyclesKernelCompiler");
			string argumentsToProgramToRun = $"\"{KernelPath}\" \"{compileTaskFile}\"";
#if ON_RUNTIME_WIN
#if DEBUG
			argumentsToProgramToRun += " inception";
#endif
#endif

			if(HostUtils.RunningOnWindows) {
				programToRun += ".exe";
			}

			// On MacOS we need to run the DLL instead of the created executable, since
			// the executable is going to be CPU specific. Running the DLL through
			// dotnet will work on both Intel and Apple Silicon
			// The dotnet folder we want lives two directories up from this
			// assembly.
			if(HostUtils.RunningOnOSX) {
				DirectoryInfo di = new DirectoryInfo(path: assemblyDirectory).Parent.Parent;
				var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x86_64";
				string dotnet_path = Path.Combine(di.FullName, "dotnet", arch, "dotnet");
				string dll = $"{programToRun}.dll";
				if(!File.Exists(path: dll)) {
					throw new FileNotFoundException($"{dll}");
				}
				argumentsToProgramToRun = $"\"{dll}\" {argumentsToProgramToRun}";
				programToRun = $"{dotnet_path}";
			}

			AddLogString($"RcCore SetupProcessStartInfo: program to run   = {programToRun}");
			AddLogString($"RcCore SetupProcessStartInfo: arguments to run = {argumentsToProgramToRun}");

			ProcessStartInfo startInfo = new ProcessStartInfo(
						fileName: programToRun,
						arguments: argumentsToProgramToRun)
			{
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				WorkingDirectory = assemblyDirectory,
				StandardOutputEncoding = Encoding.UTF8,
				StandardErrorEncoding = Encoding.UTF8,
			};

			if(HostUtils.RunningOnWindows) {
				startInfo.CreateNoWindow = true;

				// Make sure the kernel compiler child uses the same local CUDA
				// compile cache as the main process.
				var cudaCachePath = Environment.GetEnvironmentVariable("CUDA_CACHE_PATH");
				if(!string.IsNullOrEmpty(cudaCachePath))
					startInfo.Environment["CUDA_CACHE_PATH"] = cudaCachePath;
			}
			if(HostUtils.RunningOnOSX) {
				var dylib_path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(assembly.Location), "..", "..", "..", ".."));
				AddLogString($"RcCore SetupProcessStartInfo: dylib_path = {dylib_path}");
				startInfo.EnvironmentVariables.Add("DYLD_FALLBACK_LIBRARY_PATH", $"{dylib_path}");
				startInfo.Environment.Add("DYLD_FALLBACK_LIBRARY_PATH", $"{dylib_path}");
				startInfo.Environment.Add("USE_MONOLITHIC_COMPILER", "1");
			}

			AddLogString("RcCore SetupProcessStartInfo exit");
			return startInfo;
		}

		private List<List<Device>> GetDeviceListings() {
			var cd = AllSettings.RenderDevice;
			if(cd.IsMulti)
			{
				cd = cd.FirstFromMulti;
			}

			List<Device> currentDeviceGroup = (from d in Device.Devices where d.IsGpu && d.Type.Equals(cd.Type) select d).ToList();
			List<Device> otherDeviceGroup = (from d in Device.Devices where d.IsGpu && !d.Type.Equals(cd.Type) select d).ToList();
			List<Device> cudaGroup = (from d in otherDeviceGroup where d.Type.Equals(DeviceType.Cuda) select d).ToList();
			List<Device> optixGroup = (from d in otherDeviceGroup where d.Type.Equals(DeviceType.Optix) select d).ToList();
			otherDeviceGroup = (from d in otherDeviceGroup where !cudaGroup.Contains(d) && !optixGroup.Contains(d) && d.Type != DeviceType.Multi select d).ToList();

			List < List < Device >> deviceListings = new List<List<Device>>
			{
				currentDeviceGroup,
				otherDeviceGroup,
				cudaGroup,
				optixGroup,
			};

			return deviceListings;
		}

		/// <summary>
		/// Compile GPU kernels if necessary
		/// </summary>
		public void StartCompileGpuKernels()
		{
			EnsureGpuCompilePath();
			PurgeStaleCompileFiles();
			ClearLogQueues(LogQueues.CompileOutputs);
			CompileProcessFinished = false;
			CompileProcessError = false;

			CompileStartTime = DateTime.Now;
			CompileEndTime = DateTime.MinValue;

			// Anything thrown here would skip the end time below, leaving the log on "still running".
			List<List<Device>> deviceListings = new List<List<Device>>();
			try { deviceListings = GetDeviceListings(); }
			catch (Exception deviceListingException)
			{
				compileStdErr.Enqueue(deviceListingException.ToString());
				CompileProcessError = true;
			}

			// Without the compiler each device group fails with a bare Win32Exception; say what is wrong instead.
			string compiler = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location),
				"RhinoCyclesKernelCompiler" + (HostUtils.RunningOnWindows ? ".exe" : ".dll"));
			if (deviceListings.Any(listing => listing.Count > 0) && !File.Exists(compiler))
			{
				compileStdErr.Enqueue(string.Format(LOC.STR("{0} is missing, so no GPU kernels can be compiled. In a developer build, Rebuild the RhinoCyclesKernelCompiler project."), compiler));
				CompileProcessError = true;
				deviceListings.Clear();
			}

			foreach (List<Device> deviceListing in deviceListings)
			{
				if (deviceListing.Count == 0) continue;

				try
				{
					var compileTaskFile = WriteGpuDevicesFile(deviceListing);

					ProcessStartInfo startInfo = SetupProcessStartInfo(compileTaskFile);

					var process = new Process();
					process.StartInfo = startInfo;
					process.OutputDataReceived += new DataReceivedEventHandler((sender,e) => {
						if(e.Data != null)
						{
							compileStdOut.Enqueue(e.Data);
							SetCompileLog();
						}
					});
					process.ErrorDataReceived += new DataReceivedEventHandler((sender,e) => {
						if(e.Data != null)
						{
							if (e.Data.StartsWith(SyclDeviceTypeNotice, StringComparison.Ordinal))
								compileStdOut.Enqueue(e.Data);
							else
								compileStdErr.Enqueue(e.Data);
							SetCompileLog();
						}
					});
					process.Start();
					process.BeginOutputReadLine();
					process.BeginErrorReadLine();

					process.WaitForExit();

					SetCompileLog();
					CompileProcessError = process.ExitCode != 0;
					if (CompileProcessError)
					{
						string compile_failed = Localization.LocalizeString("Compile failed", 90);
						string compile_error_code = Localization.LocalizeString("Error code", 91);
						compileStdErr.Enqueue($"{compile_failed} ({compile_error_code}: {process.ExitCode})");
					}
					process.Close();
				}
				catch (Exception processException)
				{
					compileStdErr.Enqueue(processException.ToString());
					CompileProcessError = true;
				}
			}
			SetCompileLog();

			CompileProcessFinished = true;
			CompileEndTime = DateTime.Now;

		} /* end of StartCompileGpuKernel() */

		[Flags]
		public enum LogQueues {
			RhinoCycles = 0b0000_0001,
			CompileStdOut = 0b0000_0010,
			CompileStdErr = 0b0000_0100,
			CompileOutputs = CompileStdOut | CompileStdErr,
			All = RhinoCycles | CompileStdOut | CompileStdErr,
		}

		public void ClearLogQueues(LogQueues whichQueues = LogQueues.All)
		{
			if((whichQueues & LogQueues.RhinoCycles) == LogQueues.RhinoCycles) while(logStrings.Count > 0) logStrings.TryDequeue(out string _);
			if((whichQueues & LogQueues.CompileStdOut) == LogQueues.CompileStdOut) while(compileStdOut.Count > 0) compileStdOut.TryDequeue(out string _);
			if((whichQueues & LogQueues.CompileStdErr) == LogQueues.CompileStdErr) while(compileStdErr.Count > 0) compileStdErr.TryDequeue(out string _);
		}

		public void SetCompileLog()
		{
			StringBuilder sb = new StringBuilder();
			foreach(string logLine in compileStdOut) {
				sb.AppendLine(logLine);
			}
			CompileLogStdOut = sb.ToString();
			StringBuilder sberr = new StringBuilder();
			foreach(string logLine in compileStdErr) {
				sberr.AppendLine(logLine);
			}
			CompileLogStdErr = sberr.ToString();
		}

		private bool EnsureCompilerIsNotRunning()
		{
			if (HostUtils.RunningOnWindows)
			{
				Process[] processes = Process.GetProcesses();
				processes = (
					from process
					in processes
					where process.ProcessName.Contains("RhinoCycles")
					select process)
				.ToArray();

				foreach (Process process in processes)
				{
					// Kill throws when access is denied or the process is already exiting.
					try
					{
						process.Kill();
					}
					catch (System.ComponentModel.Win32Exception) { }
					catch (InvalidOperationException) { }
				}
			}
			else if(HostUtils.RunningOnOSX)
			{
				ProcessStartInfo startInfo = new ProcessStartInfo("ps", "aux")
				{
					RedirectStandardOutput = true
				};
				Process psaux = Process.Start(startInfo);
				string psauxres = psaux.StandardOutput.ReadToEnd();
				psaux.WaitForExit();
				string[] reslines = psauxres.Split(separator: '\n');
				reslines = (
					from l in reslines
					where l.Contains("dotnet") && l.Contains("RhinoCyclesKernelCompiler")
					select l
				).ToArray();

				string[] separator = new string[] { " " };
				foreach(var l in reslines) {
					var prts = l.Split(separator: separator, options: StringSplitOptions.RemoveEmptyEntries);
					if (prts.Length < 1) continue;
					Process.Start(fileName: "kill", arguments: $"-9 {prts[1]}");
				}
			}
			return true;
		}

		private bool ClearOutGpusFolder()
		{
			bool isSuccess = true;
			DirectoryInfo di = new DirectoryInfo(path: GpuCompilePath);
			if (di.Exists)
			{
				try
				{
					di.Delete(recursive: true);
				}
				catch (Exception)
				{
					isSuccess = false;
				}
			}
			return isSuccess;
		}

		private bool ClearOutCacheFolder()
		{
			bool isSuccess = true;
			string cachepath = "unknown";
			if(HostUtils.RunningOnWindows) {
				string appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
				cachepath = Path.Combine(appdata, "NVIDIA", "ComputeCache");
			}
			else if(HostUtils.RunningOnOSX)
			{
				string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
				cachepath= Path.Combine(home, ".cache", "cycles");
			}
			DirectoryInfo di = new DirectoryInfo(path: cachepath);
			if (di.Exists)
			{
				try
				{
					di.Delete(recursive: true);
				}
				catch (Exception)
				{
					isSuccess = false;
				}
			}
			return isSuccess;
		}

		public void RecompileKernels()
		{
			if (!EnsureCompilerIsNotRunning()) return;

			if (!ClearOutGpusFolder()) return;

			if (!ClearOutCacheFolder()) return;

			InitialiseGpuKernels();

		}
		ConcurrentQueue<string> logStrings = new ();
		ConcurrentQueue<string> logFlushStrings = new ();
		ConcurrentQueue<string> compileStdOut = new ();
		ConcurrentQueue<string> compileStdErr = new ();

		// SYCL prints this on stderr because Cycles sets SYCL_DEVICE_TYPE to keep Intel NPUs out (RH-99497). Not an error.
		const string SyclDeviceTypeNotice = "WARNING: The legacy environment variables SYCL_BE and SYCL_DEVICE_TYPE";

		Dictionary<StopwatchType, Stopwatch> stopwatches = new Dictionary<StopwatchType, Stopwatch>();

		TextWriter logTw = null;
		Thread logFlusherThread = null;

		public void InitializeLog()
		{
			DateTime now = DateTime.Now;
			int pid = Process.GetCurrentProcess().Id;
			int salt = rng.Next();
			string logPath = Path.Combine(DataUserPath, $"RhinoCycles{now:yyyyMMddmmHHss}-{pid}-{salt}.log");
			try
			{
				logTw = File.CreateText(logPath);
			}
			catch (Exception)
			{
				logTw = null;
			}
			StartLogFlusher();
		}

		// Disposing flushes the buffer, which throws again on a full disk.
		void CloseLogFile()
		{
			try
			{
				logTw?.Dispose();
			}
			catch (Exception) { }
			logTw = null;
		}

		private void InitializeStopwatches()
		{
			stopwatches[StopwatchType.Core] = new Stopwatch();
			stopwatches[StopwatchType.Render] = new Stopwatch();
			stopwatches[StopwatchType.Viewport] = new Stopwatch();
			stopwatches[StopwatchType.Preview] = new Stopwatch();
		}

		public void StartLogStopwatch(string marker, StopwatchType swtype = StopwatchType.Core)
		{
			if(stopwatches.Count == 0) {
				InitializeStopwatches();
			}

			Stopwatch stopWatch = stopwatches[swtype];

			string logstr = $"\n\n==============================> {marker} ({swtype})\n\n";

			logFlushStrings.Enqueue(logstr);

			logStrings.Enqueue(logstr);
			stopWatch.Restart();
		}

		public void PurgeOldLogs(bool overrideRetentionSetting)
		{
			IEnumerable<string> entries = Directory.EnumerateFiles(DataUserPath, "RhinoCycles*.log");
			if (Directory.Exists(ShaderGraphPath))
			{
				entries = entries.Concat(Directory.EnumerateFiles(ShaderGraphPath, "*.dot"));
			}
			foreach(string entry in entries)
			{
				if (File.Exists(entry)) {
					TimeSpan age = DateTime.Now - File.GetLastWriteTime(entry);
					if (age.TotalDays > It.AllSettings.RetentionDays || overrideRetentionSetting)
					{
						try
						{
							File.Delete(entry);
						}
						catch (Exception)
						{
							AddLogString($"Skipping deletion of {entry}", StopwatchType.Core);
						}
					}
				}
			}
		}
		public enum StopwatchType
		{
			Core,
			Render,
			Viewport,
			Preview,
		}

		private TimeSpan GetStopwatchElapsed(StopwatchType type)
		{
			if(stopwatches.TryGetValue(type, out Stopwatch sw)) {
				return sw.Elapsed;
			}
			return TimeSpan.MaxValue;
		}

		private void StopwatchRestart(StopwatchType type)
		{
			if(stopwatches.TryGetValue(type, out Stopwatch sw)) {
				sw.Restart();
			}
		}

		bool _flushLogs = true;
		void FlushLog()
		{
			while (_flushLogs)
			{
				DrainLogQueue();
				Thread.Sleep(200);
			}
			// Once more on the way out: StopLogFlusher can flip _flushLogs while we are asleep,
			// and the lines enqueued in that window are the shutdown lines we most want on disk.
			DrainLogQueue();
		}

		void DrainLogQueue()
		{
			while (logFlushStrings.TryDequeue(out string logstr))
			{
				if (logTw == null) continue;
				try
				{
					logTw.Write(logstr);
					logTw.Flush();
				}
				catch (Exception)
				{
					// E.g. disk full: stop writing the log file, an unhandled exception here ends Rhino.
					CloseLogFile();
				}
			}
		}

		public void StartLogFlusher()
		{
			logFlusherThread = new Thread(FlushLog);
			logFlusherThread.Start();
		}

		public void StopLogFlusher()
		{
			_flushLogs = false;
			if (logFlusherThread != null)
			{
				logFlusherThread.Join();
				logFlusherThread = null;
			}
		}

		/// <summary>
		/// Add given string to log. Decorates with timestamp, timespan since previous log line and suffix a newline character
		/// </summary>
		/// <param name="log">String to log</param>
		public void AddLogString(string log, StopwatchType swtype = StopwatchType.Core) {
			string logstr = $"{DateTime.Now} :: {GetStopwatchElapsed(swtype)} ({swtype}) |> {log}\n";
			try
			{
				logFlushStrings.Enqueue(logstr);
				//logTw.Write(logstr);
				//logTw.Flush();
			}
			catch (Exception) { }
			logStrings.Enqueue(logstr);
			StopwatchRestart(swtype);
		}

		/// <summary>
		/// Like AddLogString, but only if advanced setting RhinoCycles.VerboseLogging is set to true
		/// </summary>
		/// <param name="log">String to log</param>
		public void AddLogStringIfVerbose(string log)
		{
			if(It.AllSettings.VerboseLogging) {
				AddLogString(log);
			}
		}
		/// <summary>
		/// Get the log as a single string
		/// </summary>
		/// <returns>The log</returns>
		public string GetLog() {
			StringBuilder sb = new StringBuilder();
			foreach(string logString in logStrings)
			{
				sb.Append(logString);
			}

			return sb.ToString();
		}
	}
}
