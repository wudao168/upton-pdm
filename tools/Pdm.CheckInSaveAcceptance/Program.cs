using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.Runtime.Remoting;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class Program
{
 const BindingFlags Flags=BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
 static Assembly assembly;
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr FindWindow(string name,string text);
 [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window,uint message,IntPtr wParam,IntPtr lParam);
 [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint processId);
 [STAThread] static void Main(string[] args)
 {
  if(args.Length>0&&args[0]=="--archive-status-proxy-host") { RunArchiveStatusProxyHost(args); return; }
  if(args.Length>1&&args[1]=="--controlled-long-path-regression")
  {
   AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling",true);
   AppContext.SetSwitch("Switch.System.IO.BlockLongPaths",true);
  }
  AppDomain.CurrentDomain.AssemblyResolve+=(_,e)=>{var path=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0])),new AssemblyName(e.Name).Name+".dll");return File.Exists(path)?Assembly.LoadFrom(path):null;};
  assembly=Assembly.LoadFrom(Path.GetFullPath(args[0]));
  if(args.Length>1&&(args[1]=="--checkout-occurrence-session-regression"||args[1]=="--checkout-occurrence-session-fixture"))
  {
   try{if(args[1]=="--checkout-occurrence-session-fixture") CheckoutOccurrenceSessionFixture(args[2],args[3]); else CheckoutOccurrenceSessionScenario();}
   catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>2 && args[1]=="--saved-owner-removal")
  {try{SavedOwnerRemovalScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if (args.Length >= 3 && (args[1] == "--working-copy-ownership" || args[1] == "--hold-working-directory" || args[1] == "--working-directory-alias-regression"))
  {
   try
   {
    if (args[1] == "--hold-working-directory") HoldWorkingDirectory(args[2], args[3]);
    else if (args[1] == "--working-directory-alias-regression") WorkingDirectoryAliasScenario(args[2]).GetAwaiter().GetResult();
    else WorkingCopyOwnershipScenario(args[2]).GetAwaiter().GetResult();
   }
   catch (Exception error) { Console.WriteLine("FAIL: " + error); Environment.ExitCode = 1; }
   return;
  }
  if(args.Length>=7&&args[1]=="--native-archived-missing-acquisition")
  {
   try{var captured=NativeMissingAcquisition.FromCapturedFile(args[2],args[3],args[4],args[5],args[6]);AcquireAssemblyEditScenario(args.Length>7?args[7]:null,captured).GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;
  }
  if(args.Length>1&&args[1]=="--assembly-context-scope-metadata-replay")
  {try{AssemblyContextScopeMetadataReplay(args[2]).GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--context-scope-metadata-replay")
  {try{ContextScopeMetadataReplay(args[2]).GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--context-scoped-checkout-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await ContextScopedCheckoutScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--loaded-source-context-regression")
  {try{LoadedSourceContextScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--archive-drawing-batch-sources")
  {try{ArchiveDrawingBatchSourceScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--archived-missing-occurrences")
  {try{ArchivedMissingOccurrenceScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--drawing-association-safety")
  {try{DrawingAssociationSafetyScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--maintenance-flow-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{ReferenceActivationScenario(args[2]);await MaintenanceJournalScenario(host,args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--idle-maintenance-regression")
  {try{IdleMaintenanceScenario(args[2]).GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--controlled-download-retry-regression")
  {try{ControlledDownloadRetryScenario(args[2]).GetAwaiter().GetResult();ControlledDownloadConcurrencyScenario().GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if (args.Length > 1 && (args[1] == "--property-window-regression" || args[1] == "--property-startup-timing"))
  {
   using (var host = new Form { Opacity = 0, ShowInTaskbar = false })
   {
    host.Shown += async (_, __) =>
    {
     try { if (args[1] == "--property-window-regression") PropertyWindowScenario(host); else await PropertyStartupTimingScenario(host, args[2]); }
     catch (Exception error) { Console.WriteLine("FAIL: " + error); Environment.ExitCode = 1; }
     finally { host.Close(); }
    };
    Application.Run(host);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--required-property-index-regression")
  {try{RequiredPropertyIndexScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--committed-child-checkout-regression")
  {try{CommittedChildCheckoutScenario(args[2]).GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--postcheckin-reacquire-regression")
  {
   using(var host=new Form{Opacity=0,ShowInTaskbar=false})
   {
    host.Shown+=async(_,__)=>{try{await PostCheckinReacquireScenario(args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};
    Application.Run(host);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--assembly-root-reacquire-regression")
  {try{AssemblyRootReacquireScenario(args[2]).GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--assembly-root-lock-recovery-regression")
  {try{AssemblyRootReacquireScenario(args[2], lockRecoveryOnly: true).GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--open-context-metadata-replay")
  {try{OpenContextMetadataReplay(args[2]).GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--registration-wording-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await RegistrationWordingScenario(host,args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--linked-drawing-scope-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await LinkedDrawingScopeScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--checkout-targeted-journal-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await CheckoutTargetedJournalScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--independent-import-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await IndependentImportScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--session-renewal-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await SessionRenewalScenario();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--available-property-index-regression")
  {try{AvailablePropertyIndexScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--archive-project-confirm-ui-regression")
  {try{ArchiveProjectConfirmUiScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--context-state-transition-regression")
  {try{ContextStateTransitionScenario(args[2],args[3],args[4]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--virtual-cycle-graph-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await VirtualCycleGraphScenario(args[2],args[3]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--virtual-ancestor-reference-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await VirtualAncestorReferenceScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--version-timeout-progress-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await VersionTimeoutProgressScenario(host);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if (args.Length > 1 && args[1] == "--archive-early-metadata-regression")
  {
   try { ArchiveEarlyMetadataScenario(); }
   catch (Exception error) { Console.WriteLine("FAIL: " + error); Environment.ExitCode = 1; }
   return;
  }
  if(args.Length>1&&args[1]=="--archive-payload-size-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await ArchivePayloadSizeScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--archive-network-recovery-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await ArchiveNetworkRecoveryScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--missing-cache-policy-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await MissingCachePolicyScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--memory-copy-load-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await MemoryCopyLoadScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--archive-instance-index-regression")
  {try{ArchiveInstanceIndexScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--relocated-import-member-regression")
  {try{RelocatedImportMemberScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--unloaded-import-descendant-regression")
  {try{UnloadedImportDescendantScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--archive-final-sync-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{TargetedEditJournalScenario(Path.Combine(args[2],"journal"));CommittedCopyCacheScenario(Path.Combine(args[2],"cache"));await BackgroundArchiveSyncScenario(Path.Combine(args[2],"async"));}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--archive-loaded-save-lookup-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await ArchiveLoadedSaveLookupScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--archive-status-proxy-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await ArchiveStatusProxyScenario(host,args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--native-save-scope-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await NativeSaveScopeScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--drawing-archive-save-regression")
  {try{DrawingArchiveSaveScenario(args[2]).GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--selected-part-checkout-regression")
  {try{SelectedPartCheckoutScenario(args[2]).GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--archive-memory-batch-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await ArchiveUploadGateScenario(host,args[2],true,args.Length>3?args[3]:null);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--archive-save-state-regression")
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await Scenario(false,false);await Scenario(true,false);await Scenario(true,true);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&(args[1]=="--reference-pass-performance-regression"||args[1]=="--reference-pass-performance-baseline"))
  {using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await ReferencePassPerformanceScenario(args[2],args[1].EndsWith("baseline"));}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--lightweight-import-owner-regression")
  {try{Directory.CreateDirectory(args[2]);LightweightImportOwnerScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&(args[1]=="--archive-submission-graph-regression"||args[1]=="--archive-submission-graph-audit"))
  {try{ArchiveSubmissionGraphScenario(args[2],args.Length>3?args[3]:null,args[1].EndsWith("audit"));}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--project-state-mirror-regression")
  { using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await ProjectStateRefreshScenario();MirrorAuxiliaryReferenceScenario();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--archive-disk-benchmark")
  { try{ArchiveDiskBenchmark(args[2],args[3]).GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;}
  if(args.Length>1&&args[1]=="--archive-reservation-recovery-regression")
  { using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await ArchiveReservationRecoveryScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--archive-performance-regression")
  { using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await ArchivePerformanceScenario(host,args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--archive-upload-boundary-regression")
  { using(var host=new Form{Opacity=0,ShowInTaskbar=false}){host.Shown+=async(_,__)=>{try{await ArchiveUploadGateScenario(host,args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}return;}
  if(args.Length>1&&args[1]=="--import-update-boundary-regression")
  { try{ImportUpdateBoundaryScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return; }
  if(args.Length>1&&args[1]=="--unverified-reference-regression")
  { try{UnverifiedReferenceScenario();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return; }
  if(args.Length>1&&args[1]=="--archive-config-catalog-regression")
  {
   try{ArchiveConfigCatalogScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--saved-model-bytes-regression")
  {
   using(var host=new Form{Opacity=0,ShowInTaskbar=false})
   {host.Shown+=async(_,__)=>{try{await SavedModelBytesScenario(Path.Combine(args[2],"part"),"Part");await SavedModelBytesScenario(Path.Combine(args[2],"assembly"),"Assembly");}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};Application.Run(host);}
   return;
  }
  if(args.Length>1&&args[1]=="--whole-cycle-evidence-regression")
  {
   try{WholeCycleEvidenceScenario(args[2],args[3]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--owned-reference-resolution-regression")
  {
   try{OwnedReferenceResolutionScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--context-component-sources-regression")
  {
   try{ContextComponentSourcesScenario(args[2],args[3]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--tree-lifecycle-diagnostics-regression")
  {
   try{TreeLifecycleDiagnosticsScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--locked-context-regression")
  {
   try{LockedContextScenario(args[2],args[3]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--saved-drawing-bytes-regression")
  {
   using(var savedDrawingHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    savedDrawingHost.Shown+=async(_,__)=>{try{await SavedDrawingBytesScenario(args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{savedDrawingHost.Close();}};
    Application.Run(savedDrawingHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--archive-ui-reentrancy-regression")
  {
   try{ArchiveUiReentrancyScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-context-reference-regression")
  {
   try{ArchiveContextReferenceScenario(args[2],args[3]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-read-performance-regression")
  {
   try{ArchiveReadPerformanceScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-missing-policy-regression")
  {
   using(var warningHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    warningHost.Shown+=async(_,__)=>{try{await MissingReferencePolicyScenario(warningHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{warningHost.Close();}};
    Application.Run(warningHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--passive-tree-regression")
  {
   using(var passiveHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    passiveHost.Shown+=async(_,__)=>{try{await PassiveTreeScenario(passiveHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{passiveHost.Close();}};
    Application.Run(passiveHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--passive-drawing-data-replay")
  {
   try{PassiveDrawingDataReplay(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--selected-root-reference-regression")
  {
   try{SelectedRootReferenceScenario(args[2]).GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-project-inheritance-regression")
  {
   try{ArchiveProjectInheritanceScenario(args[2]).GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-analysis-progress-regression")
  {
   using(var analysisHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    analysisHost.Shown+=async(_,__)=>{try{await ArchiveAnalysisProgressScenario(analysisHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{analysisHost.Close();}};
    Application.Run(analysisHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--retained-local-reference-regression")
  {
   try{RetainedLocalReferenceScenario(args[2]).GetAwaiter().GetResult();LoadedWorkingReferenceScenario(args[2]).GetAwaiter().GetResult();OpenDraftJournalPreservation();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--assembly-permission-prompt-regression")
  {
   using(var host=new Form{Opacity=0,ShowInTaskbar=false})
   {
    host.Shown+=(_,__)=>{try{AssemblyPermissionPromptScenario(host,args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};
    Application.Run(host);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--assembly-insert-acquire-regression")
  {
   try{AcquireAssemblyEditScenario(args.Length>3?args[3]:"reinsert-").GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--recursive-acquisition-regression")
  {
   try{RecursiveAcquisitionScenario(args[2]).GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--selected-scope-regression")
  {
   try{SelectedScopeScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--retained-edit-reopen-regression")
  {
   try{RetainedEditReopenScenario(args[2],args.Length>3?args[3]:null).GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&(args[1]=="--controlled-cache-regression"||args[1]=="--cache-cleanup-regression"))
  {
   try{ControlledCacheScenario(args[2],args[1]=="--cache-cleanup-regression").GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--controlled-long-path-regression")
  {
   try{ControlledLongPathScenario(args[2]).GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--controlled-open-boundary-regression")
  {
   using(var host=new Form{Opacity=0,ShowInTaskbar=false})
   {
    host.Shown+=async(_,__)=>{try{await ControlledOpenBoundaryScenario(args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{host.Close();}};
    Application.Run(host);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--release-promotion-open-regression")
  {
   try{ReleasePromotionOpenScenario(args.Length>2?args[2]:null);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--committed-memory-open-regression")
  {
   try{CommittedMemoryOpenScenario(args[2]).GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--controlled-reference-lock-regression")
  {
   try{ControlledReferenceLockScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--controlled-reference-core-regression")
  {
   try{OperationRuleScenario();ControlledReferenceScenario();ControlledParameterIntegrityScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-registration-sources-regression")
  {
   try{OperationRuleScenario(verifyEarlySameNameConflicts:true);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--controlled-source-search-regression")
  {
   try{ControlledSourceSearchScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-settings-cleanup-regression")
  {
   using(var cleanupHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
   cleanupHost.Shown+=async(_,__)=>{try{await ArchiveSettingsCleanupScenario(cleanupHost,args[2]);await ArchiveSourceRepeatScenario(cleanupHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{cleanupHost.Close();}};
    Application.Run(cleanupHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--native-inventory-progress-regression")
  {
   using(var inventoryHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    inventoryHost.Shown+=async(_,__)=>{try{await NativeInventoryProgressScenario(inventoryHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{inventoryHost.Close();}};
    Application.Run(inventoryHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--archive-unchecked-filter-regression")
  {
   Application.EnableVisualStyles();
   using(var uncheckedHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    uncheckedHost.Shown+=async(_,__)=>{try{await ArchiveUncheckedFilterScenario(uncheckedHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{uncheckedHost.Close();}};
    Application.Run(uncheckedHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--drawing-model-lookup-regression")
  {
   try{DrawingModelLookupScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-relative-order-regression")
  {
   using(var relativeHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    relativeHost.Shown+=async(_,__)=>{try{await ArchiveRelativeOrderScenario(relativeHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{relativeHost.Close();}};
    Application.Run(relativeHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--archive-import-scan-regression")
  {
   using(var importScanHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    importScanHost.Shown+=async(_,__)=>{try{await ArchiveImportScanScenario(importScanHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{importScanHost.Close();}};
    Application.Run(importScanHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--archive-busy-owner-regression")
  {
   Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
   using(var busyOwnerHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    busyOwnerHost.Shown+=async(_,__)=>{try{await ArchiveBusyOwnerScenario(busyOwnerHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{busyOwnerHost.Close();}};
    Application.Run(busyOwnerHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--archive-window-residency-regression")
  {
   using(var residencyHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    residencyHost.Shown+=async(_,__)=>{try{await ArchiveWindowResidencyScenario(residencyHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{residencyHost.Close();}};
    Application.Run(residencyHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--archive-read-alias-regression")
  {
   try{ArchiveReadAliasScenario(args[2]).GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&(args[1]=="--archive-phase-info-regression"||args[1]=="--archive-window-visibility-regression"))
  {
   using(var phaseHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    phaseHost.Shown+=async(_,__)=>{try{await ArchivePhaseInfoScenario(phaseHost,args[2],args[1]=="--archive-window-visibility-regression");}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{phaseHost.Close();}};
    Application.Run(phaseHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--archive-readonly-permission-regression")
  {
   try{ArchiveReadOnlyPermissionScenario(args[2]).GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-file-locations-regression")
  {
   try{ArchiveFileLocationsScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--reference-notice-contracts-regression")
  {
   try{ReferenceNoticeContractsScenario().GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--last-document-reopen-regression")
  {
   try{LastDocumentReopenScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;
  }
  if(args.Length>1&&args[1]=="--native-file-open-safety-regression")
  {
   try{NativeFileOpenSafetyScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;
  }
  if(args.Length>1&&args[1]=="--checkout-consistency-regression")
  {
   try{CheckoutConsistencyScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;
  }
  if(args.Length>1&&args[1]=="--managed-save-reference-load-regression")
  {
   try{ManagedSaveReferenceLoadScenario(args[2]);SavedAssemblyPartActivationScenario(args[2]);DraftReferenceLoadScenario(Path.Combine(args[2], "draft-load"));}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;
  }
  if(args.Length>1&&args[1]=="--saved-insertion-completion-regression")
  {
   try{SavedInsertionCompletionScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;
  }
  if(args.Length>1&&args[1]=="--background-tree-safety-regression")
  {
   try{BackgroundTreeSafetyScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&(args[1]=="--archive-reference-recovery-regression"||args[1]=="--archive-shared-source-regression"
   ||args[1]=="--archive-reference-rescan-regression"))
  {
   try{ArchiveReferenceRecoveryScenario(args[2],args[1]=="--archive-shared-source-regression",
    args[1]=="--archive-reference-rescan-regression").GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-dependency-paths-regression")
  {
   try{ArchiveDependencyPathScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--dialog-owner-layer-regression")
  {
   using(var ownerHost=new Form{Opacity=0,ShowInTaskbar=false,Text="SolidWorks 所属窗口模拟"})
   {
    ownerHost.Shown+=async(_,__)=>{try{await DialogOwnerLayerScenario(ownerHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{ownerHost.Close();}};
    Application.Run(ownerHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--workspace-navigation-speed-regression")
  {
   using(var navigationHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    navigationHost.Shown+=async(_,__)=>{try{await WorkspaceNavigationSpeedScenario(navigationHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{navigationHost.Close();}};
    Application.Run(navigationHost);
   }
   return;
  }
  if(args.Length>1&&(args[1]=="--workspace-inline-project-regression"||args[1]=="--workspace-project-selection-regression"||args[1]=="--workspace-cache-recovery-regression"||args[1]=="--workspace-cache-real-replay"))
  {
   using(var workspaceHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    workspaceHost.Shown+=async(_,__)=>{try{if(args[1]=="--workspace-cache-real-replay")await WorkspaceRealCacheReplayScenario(args[2],args[3]);else if(args[1]=="--workspace-cache-recovery-regression")await WorkspaceCacheRecoveryScenario(workspaceHost,args[2]);else if(args[1]=="--workspace-project-selection-regression")await WorkspaceProjectSelectionScenario(workspaceHost,args[2]);else await WorkspaceInlineProjectScenario(workspaceHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{workspaceHost.Close();}};
    Application.Run(workspaceHost);
   }
   return;
  }
  if(args.Length>1&&(args[1]=="--embedded-design-table-file"||args[1]=="--embedded-design-table-clean"||args[1]=="--embedded-static-picture-file"))
  {
   try
   {
    var bytes=File.ReadAllBytes(args[2]);var ole=Type("PdmAddin").GetField("application",Flags).FieldType.Assembly.GetType("SolidWorks.Interop.sldworks.SwOLEObject",true);
    var item=new Proxy(ole,call=>call.MethodName=="get_IsLinked"?false:call.MethodName=="get_Clsid"?(args[1]=="--embedded-static-picture-file"?"{00000316-0000-0000-C000-000000000046}":"{00020830-0000-0000-C000-000000000046}"):call.MethodName=="get_Buffer"?bytes:call.MethodName=="get_BufferSize"?bytes.Length:throw new Exception(call.MethodName)).GetTransparentProxy();
    if(args[1]=="--embedded-design-table-clean")
    {
     var data=(byte[])Type("ArchiveEmbeddedPackageInspection").GetMethod("ReadWorkbook",Flags).Invoke(null,new[]{item});
     var clean=(byte[])Type("ArchiveEmbeddedPackageInspection").GetMethod("RemoveWorkbookLinks",Flags).Invoke(null,new object[]{data});File.WriteAllBytes(args[3],clean);
    }
    else if(!(bool)Type("ArchiveEmbeddedPackageInspection").GetMethod("IsSelfContained",Flags).Invoke(null,new[]{item}))throw new Exception("真实内嵌设计表未通过自包含核对");
    Console.WriteLine(args[1]=="--embedded-static-picture-file"?"PASS: actual native static picture is self-contained; complete stored bitmap validated without activation or pixel changes":"PASS: actual native embedded design table is self-contained; bytes inspected without Excel activation or configuration changes");
   }
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;
  }
  if(args.Length>1&&args[1]=="--archive-native-process-regression")
  {
   try{ArchiveNativeProcessScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;
  }
  if(args.Length>1&&args[1]=="--archive-status-layout-regression")
  {
   using(var statusHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    statusHost.Shown+=async(_,__)=>{try{await ArchiveStatusLayoutScenario(statusHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{statusHost.Close();}};
    Application.Run(statusHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--archive-native-reference-regression")
  {
   try{ArchiveNativeReferenceScenario(args[2]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;
  }
  if(args.Length>1&&args[1]=="--archive-project-picker-regression")
  {
   using(var projectHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    projectHost.Shown+=async(_,__)=>{try{await ArchiveProjectPickerScenario(projectHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{projectHost.Close();}};
    Application.Run(projectHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--native-materialization-regression")
  {
   try{NativeMaterializationScenario(args[2]).GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;
  }
  if(args.Length>1&&args[1]=="--compact-staging-binding-regression")
  {
   try{CompactStagingBindingScenario(args[2]).GetAwaiter().GetResult();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}return;
  }
  if(args.Length>1&&args[1]=="--historical-reference-repair-regression")
  {
   using(var historicalHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    historicalHost.Shown+=async(_,__)=>{try{await HistoricalReferenceRepairScenario(args[2],args[3]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{historicalHost.Close();}};
    Application.Run(historicalHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--archive-confirm-selection-regression")
  {
   using(var confirmHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    confirmHost.Shown+=async(_,__)=>{try{await ArchiveConfirmSelectionScenario(confirmHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{confirmHost.Close();}};
    Application.Run(confirmHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--delete-permission-guard-regression")
  {
   try{DeletePermissionGuardScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--acquire-assembly-edit-regression")
  {
   try{AcquireAssemblyEditScenario().GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--compact-working-acquisition")
  {
   try{CompactWorkingAcquisition().GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-structure-reuse-regression")
  {
   try{ArchiveStructureReuseScenario().GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--new-drawing-discovery-regression")
  {
   using(var discoveryHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    discoveryHost.Shown+=async(_,__)=>{try{await NewDrawingDiscoveryScenario(args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{discoveryHost.Close();}};
    Application.Run(discoveryHost);
   }
   return;
  }
  if(args.Length>1&&(args[1]=="--archive-selection-columns-regression"||args[1]=="--legacy-drawing-index-regression"))
  {
   using(var selectionHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    selectionHost.Shown+=async(_,__)=>{try{if(args[1]=="--archive-selection-columns-regression")await ArchiveSelectionColumnsScenario(selectionHost,args[2]);else await LegacyDrawingIndexScenario(args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{selectionHost.Close();}};
    Application.Run(selectionHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--archive-checked-visibility-regression")
  {
   using(var checkedHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    checkedHost.Shown+=async(_,__)=>{try{await ArchiveCheckedVisibilityScenario(checkedHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{checkedHost.Close();}};
    Application.Run(checkedHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--discard-owner-repeat-regression")
  {
   using(var ownerHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    ownerHost.Shown+=async(_,__)=>{try{await DiscardOwnerRepeatScenario();}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{ownerHost.Close();}};
    Application.Run(ownerHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--assembly-noop-discard-regression")
  {
   using(var assemblyHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    assemblyHost.Shown+=async(_,__)=>{try{await AssemblyNoopDiscardScenario(args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{assemblyHost.Close();}};
    Application.Run(assemblyHost);
   }
   return;
  }
  if (args.Length > 1 && args[1] == "--unchanged-part-discard-regression")
  {
   try { UnchangedPartDiscardScenario().GetAwaiter().GetResult(); }
   catch (Exception error)
   {
    Console.WriteLine("FAIL: " + error.GetType().Name + " " + error.Message);
    Environment.ExitCode = 1;
   }
   return;
  }
  if(args.Length>1&&args[1]=="--archive-auto-scope-regression")
  {
   using(var scopeHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    scopeHost.Shown+=async(_,__)=>{try{await ArchiveAutoScopeScenario(scopeHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{scopeHost.Close();}};
    Application.Run(scopeHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--drawing-checkout-latest-regression")
  {
   using(var drawingGetHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    drawingGetHost.Shown+=async(_,__)=>{try{await DrawingCheckoutLatestScenario(args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{drawingGetHost.Close();}};
    Application.Run(drawingGetHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--linked-drawing-discard-regression")
  {
   using(var linkedHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    linkedHost.Shown+=async(_,__)=>{try{await LinkedDrawingDiscardScenario();}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{linkedHost.Close();}};
    Application.Run(linkedHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--drawing-open-context-regression")
  {
   using(var drawingHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    drawingHost.Shown+=async(_,__)=>{try{await DrawingOpenContextScenario();}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{drawingHost.Close();}};
    Application.Run(drawingHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--compare-brand-baseline")
  {
   try{CompareBrandBaseline(args[2],args[3]);}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-compact-workflow-regression")
  {
   using(var compactHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    compactHost.Shown+=async(_,__)=>{try{await ArchiveCompactWorkflowScenario(compactHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{compactHost.Close();}};
    Application.Run(compactHost);
   }
   return;
  }
  if(args.Length>1&&(args[1]=="--paired-drawing-workflow-regression"||args[1]=="--paired-drawing-sheet-regression"))
  {
   using(var pairedHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    pairedHost.Shown+=async(_,__)=>{try{if(args[1]=="--paired-drawing-sheet-regression")await DrawingSheetBatchScenario(args[2]);else await PairedDrawingWorkflowScenario();}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{pairedHost.Close();}};
    Application.Run(pairedHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--native-drawing-qr-removal-regression")
  {
   try{NativeDrawingQrRemovalScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-selection-rules-regression")
  {
   using(var archiveHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    archiveHost.Shown+=async(_,__)=>{try{await ArchiveSelectionRulesScenario(archiveHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{archiveHost.Close();}};
    Application.Run(archiveHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--archive-progress-refresh-regression")
  {
   Exception progressFailure=null;
   using(var progressHost=new Form{Width=1200,Height=900,ShowInTaskbar=false,Opacity=0})
   {
    progressHost.Shown+=async(_,__)=>{try{await ArchiveProgressRefreshScenario(progressHost,args[2]);}
     catch(Exception error){progressFailure=error;}finally{progressHost.Close();}};
    Application.Run(progressHost);
   }
   if(progressFailure!=null){Console.WriteLine("FAIL: "+progressFailure);Environment.ExitCode=1;}return;
  }
  if(args.Length>1&&args[1]=="--archive-session-regression")
  {
   using(var archiveHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    archiveHost.Shown+=async(_,__)=>{try{await ArchiveSessionScenario(archiveHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{archiveHost.Close();}};
    Application.Run(archiveHost);
   }
   return;
  }
  if(args.Length>1&&(args[1]=="--acquire-window-regression"||args[1]=="--acquire-window-failure-regression"||args[1]=="--acquire-missing-regression"))
  {
   using(var acquireHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    acquireHost.Shown+=async(_,__)=>{try{await AcquireWindowRecoveryScenario(args[1]=="--acquire-window-failure-regression",args[1]=="--acquire-missing-regression");}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{acquireHost.Close();}};
    Application.Run(acquireHost);
   }
   return;
  }
  if(args.Length>1&&(args[1]=="--design-tree-columns-regression"||args[1]=="--design-tree-bulk-selection"||args[1]=="--design-tree-bulk-baseline"))
  {
   using(var columnsHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    columnsHost.Shown+=async(_,__)=>{try{if(args[1]=="--design-tree-columns-regression")await DesignTreeColumnsScenario(columnsHost,args[2]);else await DesignTreeBulkSelectionScenario(columnsHost,args[2],args[1]=="--design-tree-bulk-baseline");}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{columnsHost.Close();}};
    Application.Run(columnsHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--workspace-root-choice-regression")
  {
   using(var workspaceHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    workspaceHost.Shown+=async(_,__)=>{try{await WorkspaceRootChoiceScenario(workspaceHost);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{workspaceHost.Close();}};
    Application.Run(workspaceHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--window-preview-drawing-regression")
  {
   try{DrawingEditingScenario();}catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--document-switch-tree-regression")
  {
   using(var switchHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    switchHost.Shown+=async(_,__)=>{try{await DocumentSwitchTreeScenario(switchHost,args[2]);}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{switchHost.Close();}};
    Application.Run(switchHost);
   }
   return;
  }
  if(args.Length>1&&(args[1]=="--window-tree-speed-regression"||args[1]=="--indexed-component-selection-regression"))
  {
   using(var windowHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    windowHost.Shown+=async(_,__)=>{try
     {
      if(args[1]=="--window-tree-speed-regression") await WindowTreeSpeedScenario(windowHost);
      else
      {
       windowHost.ClientSize=new Size(800,1000);
       await IndexedComponentSelectionScenario(windowHost);
       await WindowViewStateScenario(windowHost);
      }
     }
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{windowHost.Close();}};
    Application.Run(windowHost);
   }
   return;
  }
  if(args.Length>1&&(args[1]=="--permission-operation-speed-regression"||args[1]=="--discard-permission-summary-regression"))
  {
   using(var permissionHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    permissionHost.Shown+=async(_,__)=>
    {
     try
     {
      if (args[1]=="--permission-operation-speed-regression") await LatestReadOnlyWorkingScenario(true);
      await DiscardFocusScenario(true, args[1]=="--discard-permission-summary-regression");
     }
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{permissionHost.Close();}};
    Application.Run(permissionHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--discard-focus-open-speed-regression")
  {
   using(var speedHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    speedHost.Shown+=async(_,__)=>{try{await DiscardFocusScenario();ControlledNativeFirstScenario();await ControlledDownloadConcurrencyScenario();}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{speedHost.Close();}};
    Application.Run(speedHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--missing-readonly-open-regression")
  {
   try { ControlledNativeFirstScenario(true); }
   catch(Exception error) { Console.WriteLine("FAIL: "+error.GetType().FullName+": "+error.Message); Environment.ExitCode=1; }
   return;
  }
  if(args.Length>1&&args[1]=="--latest-readonly-working-regression")
  {
   using(var latestHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    latestHost.Shown+=async(_,__)=>{try{await LatestReadOnlyWorkingScenario();}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{latestHost.Close();}};
    Application.Run(latestHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--activated-working-edit-regression")
  {
   try{ActivatedWorkingEditScenario(args[2]).GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--open-activation-identity-regression")
  {
   try{OpenActivationIdentityScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--deep-working-path-replacement-regression")
  {
   try{DeepWorkingPathReplacementScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--discard-working-path-regression")
  {
   using(var discardHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    discardHost.Shown+=async(_,__)=>{try{await DiscardWorkingPathScenario();}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{discardHost.Close();}};
    Application.Run(discardHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--batch-changed-selection-regression")
  {
   try{BatchChangedSelectionScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--historical-scope-regression")
  {
   try{HistoricalReferenceScopeScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&(args[1]=="--tree-refresh-regression"||args[1]=="--working-copy-reuse-regression"))
  {
   using(var regressionHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    regressionHost.Shown+=async(_,__)=>{try{
     if(args[1]=="--tree-refresh-regression")await TreeRefreshScenario(regressionHost);
     else await WorkingCopyReuseScenario(args[2]);
    }catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{regressionHost.Close();}};
    Application.Run(regressionHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--drawing-sheet-reference-regression")
  {
   try{DrawingSheetReferenceScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--browser-native-scope-regression")
  {
   try{BrowserNativeScopeScenario();BrowserCompanionPreviewScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--own-file-context-regression")
  {
   try{OwnFileContextScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>2&&args[1]=="--worker-preview-state-regression")
  {
   try{WorkerPreviewStateScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--browser-preview-regression")
  {
   try{BrowserPreviewRecoveryScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--pending-index-regression")
  {
   try{PendingIndexCompletionScenario().GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--drawing-candidate-index-regression")
  {
   try{DrawingCandidateIndexScenario(args.Length>2?args[2]:"all").GetAwaiter().GetResult();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--partial-property-card-regression")
  {
   try{PartialPropertyReadCheck();PartialPropertyCardScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--batch-property-write-regression")
  {
   try{BatchPropertyWriteScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--configuration-regression")
  {
   try{ReferenceConfigurationPropertiesScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--rule-switch-regression")
  {
   try{RuleSwitchScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--archive-temporary-drawing-close-regression")
  {
   try{CommittedArchiveDrawingWindowScenario(args[2]);}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&(args[1]=="--linked-archive-regression"||args[1]=="--linked-drawing-plan-regression"))
  {
   using(var linkedHost=new Form{Opacity=0,ShowInTaskbar=false})
   {
    linkedHost.Shown+=async(_,__)=>{try{await LinkedArchiveScenario(args[1]=="--linked-drawing-plan-regression");}
     catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}finally{linkedHost.Close();}};
    Application.Run(linkedHost);
   }
   return;
  }
  if(args.Length>1&&args[1]=="--formal-rules-regression")
  {
   try{OperationRuleScenario();LegacyDesignReferenceScenario();ControlledReferenceScenario();ControlledParameterIntegrityScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--historical-owner-regression")
  {
   try{HistoricalOwnerScenario();BusyControlledOpenScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  if(args.Length>1&&args[1]=="--design-dependency-regression")
  {
   try{NativeDesignDependencyScenario();LegacyDesignReferenceScenario();ControlledParameterIntegrityScenario();}
   catch(Exception error){Console.WriteLine("FAIL: "+error);Environment.ExitCode=1;}
   return;
  }
  Exception failure=null;
  using(var host=new Form{Opacity=0,ShowInTaskbar=false})
  using(var timer=new System.Windows.Forms.Timer{Interval=50})
  {
   timer.Tick+=(_,__)=>{var dialog=FindWindow("#32770","整体存档前保存文件");if(dialog!=IntPtr.Zero){GetWindowThreadProcessId(dialog,out var ownerProcess);if(ownerProcess==(uint)System.Diagnostics.Process.GetCurrentProcess().Id)SendMessage(dialog,0x111,new IntPtr(6),IntPtr.Zero);}if(args.Length>1){dialog=FindWindow("#32770","UPLM");if(dialog!=IntPtr.Zero){GetWindowThreadProcessId(dialog,out var process);if(process==(uint)System.Diagnostics.Process.GetCurrentProcess().Id)SendMessage(dialog,0x111,new IntPtr(1),IntPtr.Zero);}}};
   host.Shown+=async (_,__)=>{try{if(args.Length>1&&args[1]=="--scoped-edit-regression"){await ScopedEditArchiveScenario();return;}if(args.Length>1&&args[1]=="--archive-usability-regression"){ArchiveUsabilityScenario();return;}if(args.Length>1&&args[1]=="--drawing-edit-regression"){DrawingEditingScenario();return;}if(args.Length>1&&args[1]=="--rename-fill-regression"){ComponentRenameAndFillScenario(host);return;}if(args.Length>1&&args[1]=="--document-rename-regression"){RootRenameScenario();return;}if(args.Length>1&&args[1]=="--archive-network-regression"){await ArchiveNetworkScenario();return;}if(args.Length>1&&args[1]=="--cycle-scan-regression"){VisualReferenceCycleScenario();return;}if(args.Length>1&&args[1]=="--strict-scan-matrix"){VisualReferenceCycleScenario();StrictScanMatrix();SixDrawingDiscoveryScenario();NativeManifestScenario();RootRenameScenario();PlannedTaskTimerScenario(host);SuppressedReadScenario();return;}if(args.Length>1){await OpenDispatcherScenario(args[1]=="--expect-handle-failure");return;}DrawingEditingScenario();await OpenDispatcherScenario(false);VisualReferenceCycleScenario();StrictScanMatrix();SixDrawingDiscoveryScenario();NativeManifestScenario();RootRenameScenario();ComponentRenameAndFillScenario(host);PlannedTaskTimerScenario(host);DrawingDiscoveryScenario();ControlledReferenceScenario();ControlledScannerScenario();SearchScopeScenario();PropertyCompletenessScenario();await PreflightGateScenario(host);await ArchiveNetworkScenario();await LatePreparationGate(host);ArchiveUsabilityScenario();await ScopedEditArchiveScenario();SuppressedReadScenario();ReadOnlyOpenScenario();DiagnosticTabScenario(host);CenteringScenario();CloseReferencedScenario();await EntryScenario(host);await Scenario(false,false);await Scenario(true,false);await Scenario(true,true);}catch(Exception e){failure=e;}finally{host.Close();}};
   timer.Start();Application.Run(host);
  }
  if(failure!=null){Console.WriteLine("FAIL: "+failure.ToString());if(failure.InnerException!=null)Console.WriteLine("INNER: "+failure.InnerException.GetType().FullName+" "+failure.InnerException.Message);Environment.ExitCode=1;}
 }
 static async Task OpenDispatcherScenario(bool expectOldFailure)
 {
  var owner=Thread.CurrentThread.ManagedThreadId;
  using(var control=new LifecycleControl{Visible=false})
  {
   var context=(SynchronizationContext)New("TaskPaneSynchronizationContext",control);
   var before=new TaskCompletionSource<int>();
   await Task.Run(()=>context.Post(_=>before.SetResult(Thread.CurrentThread.ManagedThreadId),null));
   var actual=await before.Task;
   if(expectOldFailure)
   {
    if(actual==owner)throw new Exception("Legacy context did not reproduce thread-pool fallback");
    var invoke=new TaskCompletionSource<string>();context.Post(_=>{try{control.BeginInvoke((Action)(()=>{}));invoke.SetResult("unexpected success");}catch(InvalidOperationException error){invoke.SetResult(error.Message);}},null);
    if(!(await invoke.Task).Contains("Invoke"))throw new Exception("Legacy HWND error not reproduced");
    Console.WriteLine("PASS: reproduced legacy worker-thread fallback and the same Invoke/BeginInvoke error before HWND creation");
   }
   else
   {
    if(actual!=owner||control.IsHandleCreated)throw new Exception("Before-handle callback used the wrong thread or created the task-pane HWND");
    var handle=control.Handle;control.RemoveHandle();
    var after=new TaskCompletionSource<int>();
    await Task.Run(()=>context.CreateCopy().Post(_=>after.SetResult(Thread.CurrentThread.ManagedThreadId),null));
    if(await after.Task!=owner||control.IsHandleCreated)throw new Exception("Handle destruction or copied context changed callback ownership");
    var sent=0;await Task.Run(()=>context.Send(_=>sent=Thread.CurrentThread.ManagedThreadId,null));
    if(sent!=owner)throw new Exception("Send callback escaped the SW UI thread");
    control.Dispose();var cancelled=new TaskCompletionSource<int>();context.Post(_=>cancelled.SetResult(Thread.CurrentThread.ManagedThreadId),null);
    if(await cancelled.Task!=owner)throw new Exception("Cancellation cleanup escaped the UI thread after pane disposal");
    Console.WriteLine("PASS: Post, Send and copied contexts stay on owner UI thread before handle creation, after destruction and during disposal cleanup");
   }
  }
  if(expectOldFailure)return;
  foreach(var mode in new[]{"before-handle","destroyed-handle","worker","disconnect"})
  {
   var plugin=New("PdmAddin");var appType=Type("PdmAddin").GetField("application",Flags).FieldType;
   var modelType=appType.Assembly.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true);
   var path=Path.Combine(Path.GetTempPath(),"open-dispatcher-"+Guid.NewGuid().ToString("N")+".SLDPRT");var opens=0;
   var model=new Proxy(modelType,call=>call.MethodName=="GetPathName"?path:throw new Exception("Unexpected model call "+call.MethodName)).GetTransparentProxy();
   object activeModel=null;
   SetField(plugin,"application",new Proxy(appType,call=>{
    if(Thread.CurrentThread.ManagedThreadId!=owner)throw new Exception("Native SW call reached worker thread");
    if(call.MethodName=="get_ActiveDoc")return activeModel;
    if(call.MethodName=="GetDocuments")return opens==0?Array.Empty<object>():new[]{model};
    if(call.MethodName=="OpenDoc6"){opens++;return model;}
    if(call.MethodName=="ActivateDoc3"){activeModel=model;return model;}
    throw new Exception("Unexpected SW call "+call.MethodName);
   }).GetTransparentProxy());
   using(var pane=(Control)New("PdmTaskPaneControl","句柄生命周期测试"))
   {
    pane.Visible=false;SetField(plugin,"taskPaneControl",pane);
    if(pane.IsHandleCreated)throw new Exception("Fixture unexpectedly created task pane HWND");
    var update=new TaskCompletionSource<int>();
    await Task.Run(()=>Type("PdmTaskPaneControl").GetMethod("RunOnUiThread",Flags).Invoke(pane,new object[]{(Action)(()=>update.SetResult(Thread.CurrentThread.ManagedThreadId))}));
    if(await update.Task!=owner||pane.IsHandleCreated)throw new Exception("Before-handle background status update escaped UI thread");
    if(!expectOldFailure)Type("PdmAddin").GetMethod("GetTaskPaneSynchronizationContext",Flags).Invoke(plugin,null);
    if(mode=="destroyed-handle"){var handle=pane.Handle;typeof(Control).GetMethod("DestroyHandle",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(pane,null);}
    Action queue=()=>Type("PdmAddin").GetMethod("QueueOpenDocument",Flags).Invoke(plugin,new object[]{path,Enum.ToObject(Type("CadDocumentKind"),1),"Default",false,null,null});
    if(mode=="worker")await Task.Run(queue);else queue();
    if(mode=="disconnect"){SetField(plugin,"disconnecting",true);pane.Dispose();}
    for(var i=0;i<100&&(int)Field(plugin,"openOperationInProgress")!=0;i++)await Task.Delay(10);
    if((int)Field(plugin,"openOperationInProgress")!=0||(int)Field(plugin,"workspaceOperationInProgress")!=0)throw new Exception("Open operation remained busy");
    var expected=expectOldFailure||mode=="disconnect"?0:1;
    if(opens!=expected)throw new Exception("Queued open was lost, duplicated or executed after disconnect: "+mode);
    Console.WriteLine("PASS: "+(expectOldFailure?"reproduced legacy QueueOpenDocument handle failure":"queued native open exactly once")+" "+mode);
   }
  }
  if(!expectOldFailure)
  {
   var plugin=New("PdmAddin");using(var client=(IDisposable)New("PdmApiClient","http://fixture.invalid/"))
   using(var listener=(IDisposable)New("SolidWorksOpenRequestListener"))
   {
    ((HttpClient)Field(client,"httpClient")).DefaultRequestHeaders.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer","fixture");
    SetField(plugin,"apiClient",client);SetField(plugin,"controlledOpenListener",listener);
    var request=New("SolidWorksOpenRequest");Set(request,"Mode","LatestReadOnly");SetField(plugin,"pendingControlledOpenRequest",request);
    var appType=Type("PdmAddin").GetField("application",Flags).FieldType;
    SetField(plugin,"application",new Proxy(appType,call=>new ReturnMessage(null,new object[]{0,"",false},3,call.LogicalCallContext,call)).GetTransparentProxy());
    Type("PdmAddin").GetMethod("TryStartControlledOpenRequest",Flags).Invoke(plugin,null);
    if(Field(plugin,"pendingControlledOpenRequest")!=request)throw new Exception("Startup request disappeared before task pane initialization");
    Console.WriteLine("PASS: client startup request retained until pane dispatcher initializes");
   }
  }
 }
 static void RootRenameScenario()
 {
  var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var interop=appType.Assembly;
  var recoveryField=Type("PdmAddin").GetField("documentRenameRecoveryDirectory",Flags);var previousRecovery=recoveryField.GetValue(null);
  foreach(var mode in new[]{"context-and-drawing","read-only-local-dependent","embedded-virtual","owned-dependent","open-dependent","replace-failure","reopen-failure","native-omits-drawing","concurrent-edit","concurrent-before-write","pending-dependent","pending-save-error","pending-save-omits-file"})
  {
   var folder=Path.Combine(Path.GetTempPath(),"pdm-root-rename-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
   var oldPath=Path.Combine(folder,"旧总装.SLDASM");var newPath=Path.Combine(folder,"P700017-3.00.00.SLDASM");
   var part=Path.Combine(folder,"PART.SLDPRT");var drawing=Path.Combine(folder,"不同名工程图.SLDDRW");
   var virtualPath=Path.Combine(folder,"EMBEDDED.SLDPRT");if(mode=="embedded-virtual")File.WriteAllText(virtualPath,"embedded original bytes");
   var recovery=Path.Combine(folder,"recovery");recoveryField.SetValue(null,recovery);
   File.WriteAllText(oldPath,"original assembly bytes");File.WriteAllText(part,"original part bytes");File.WriteAllText(drawing,"original drawing bytes");
   var pendingMode=mode.StartsWith("pending-");var pendingSave=pendingMode;var savedPart=Path.Combine(folder,"OLD-PART.SLDPRT");
   if(pendingMode)File.Move(part,savedPart);
   if(mode=="read-only-local-dependent")File.SetAttributes(part,FileAttributes.ReadOnly);
   var loaded=true;var openPath=oldPath;var closes=0;var replaces=0;var cwd="original-working-directory";
   object model=null,extension=null;
   var pack=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.PackAndGo",true),call=>{
    if(call.MethodName=="set_IncludeDrawings"||call.MethodName=="set_IncludeSuppressed")return null;
    if(call.MethodName=="GetDocumentNames"){var output=(object[])call.Args.Clone();output[0]=mode=="native-omits-drawing"&&openPath==newPath?new[]{openPath,part}:new[]{openPath,pendingSave?savedPart:part,drawing};return new ReturnMessage(true,output,output.Length,call.LogicalCallContext,call);}throw new Exception(call.MethodName);
   }).GetTransparentProxy();
   extension=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true),call=>call.MethodName=="GetPackAndGo"?pack:call.MethodName=="HasRenamedDocuments"?false:throw new Exception(call.MethodName)).GetTransparentProxy();
   var configuration=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Configuration",true),call=>call.MethodName=="get_Name"?"CONFIG-A":throw new Exception(call.MethodName)).GetTransparentProxy();
   var manager=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ConfigurationManager",true),call=>call.MethodName=="get_ActiveConfiguration"?configuration:throw new Exception(call.MethodName)).GetTransparentProxy();
   model=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>{
    switch(call.MethodName){case "GetPathName":return openPath;case "GetTitle":return Path.GetFileName(openPath);case "GetSaveFlag":return pendingSave;
     case "Save3":if(pendingSave){if(mode=="pending-save-error"){call.Args[1]=1;return true;}pendingSave=false;if(mode!="pending-save-omits-file")File.Move(savedPart,part);}return true;
     case "get_ConfigurationManager":return manager;case "get_Extension":return extension;default:throw new Exception(call.MethodName);}
   }).GetTransparentProxy();
   var dependent=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetPathName"?part:call.MethodName=="get_Visible"?true:call.MethodName=="IsOpenedReadOnly"?false:throw new Exception(call.MethodName)).GetTransparentProxy();
   var app=new Proxy(appType,call=>{
    switch(call.MethodName)
    {
     case "GetCurrentWorkingDirectory":return cwd;case "SetCurrentWorkingDirectory":cwd=(string)call.Args[0];return true;
     case "GetDocuments":return loaded?(mode=="open-dependent"?new[]{model,dependent}:new[]{model}):new object[0];
     case "GetDocumentDependencies2":var path=(string)call.Args[0];if(path==virtualPath)throw new Exception("Embedded component read independently");return path==part||path==savedPart||path==drawing?new[]{"CONTEXT",File.ReadAllText(path).Contains("new-context")?newPath:oldPath}:new string[0];
     case "CloseDoc":loaded=false;closes++;return null;
     case "ReplaceReferencedDocument":replaces++;var target=(string)call.Args[0];if(mode=="replace-failure"&&target==drawing)return false;
      if(mode=="concurrent-edit"&&target==drawing)File.WriteAllText(part,"external user change");if(mode=="concurrent-before-write"&&target==part)File.WriteAllText(drawing,"external drawing change");File.AppendAllText(target,"|new-context");return true;
     case "OpenDoc6":var requested=(string)call.Args[0];if(mode=="reopen-failure"&&requested==newPath){call.Args[4]=1;call.Args[5]=0;return null;}openPath=requested;loaded=true;call.Args[4]=0;call.Args[5]=0;return model;
     case "ActivateDoc3":return model;
     default:throw new Exception("Unexpected rename application call "+call.MethodName);
    }
   }).GetTransparentProxy();
   var plugin=New("PdmAddin");SetField(plugin,"application",app);SetField(plugin,"authenticatedUsername","tester");
   var root=New("CadTreeNode");Set(root,"FullPath",oldPath);Set(root,"FileName",Path.GetFileName(oldPath));Set(root,"Kind",Enum.Parse(Type("CadDocumentKind"),"Assembly"));
   foreach(var path in new[]{part,drawing}){var node=New("CadTreeNode");Set(node,"FullPath",path);Set(node,"FileName",Path.GetFileName(path));Set(node,"Kind",Enum.Parse(Type("CadDocumentKind"),path==part?"Part":"Drawing"));if(mode=="owned-dependent"&&path==part){Set(node,"DocumentId",Guid.NewGuid());Set(node,"CheckedOutBy","other-user");}((IList)Get(root,"Children")).Add(node);}
   if(pendingMode){var pending=((IList)Get(root,"Children"))[0];Set(pending,"SourceReferencePath",savedPart);Set(pending,"IsRenamePendingSave",true);}
   if(mode=="embedded-virtual"){var node=New("CadTreeNode");Set(node,"FullPath",virtualPath);Set(node,"Status",Enum.Parse(Type("CadReferenceStatus"),"Virtual"));((IList)Get(root,"Children")).Add(node);}
   SetField(plugin,"currentTree",root);var rejected=false;Exception renameError=null;
   try{Type("PdmAddin").GetMethod("RenameRootDocumentAndReferences",Flags).Invoke(plugin,new object[]{root,model,newPath,null});}
   catch(TargetInvocationException error)when(error.InnerException is IOException||error.InnerException is InvalidOperationException){rejected=true;renameError=error.InnerException;}
   var success=mode=="context-and-drawing"||mode=="read-only-local-dependent"||mode=="embedded-virtual"||mode=="pending-dependent";
   if(rejected==success||cwd!="original-working-directory"||(int)Field(plugin,"draftSnapshotInProgress")!=0)throw new Exception("Incorrect rename result "+mode+" "+renameError);
   if(success){if(File.Exists(oldPath)||!File.Exists(newPath)||File.ReadAllText(newPath)!="original assembly bytes"||!File.ReadAllText(part).Contains("new-context")||!File.ReadAllText(drawing).Contains("new-context")||openPath!=newPath)throw new Exception("Rename lost bytes, references or active model");}
   else if(pendingMode){if(!File.Exists(oldPath)||File.Exists(newPath)||File.Exists(part)||File.ReadAllText(savedPart)!="original part bytes"||closes!=0||replaces!=0)throw new Exception("Failed child save moved root or lost original bytes");}
   else if(mode=="concurrent-edit"){if(File.ReadAllText(part)!="external user change"||!Directory.EnumerateFiles(recovery,"rename.json",SearchOption.AllDirectories).Any())throw new Exception("Concurrent edit overwritten or recovery omitted");}
   else if(mode=="concurrent-before-write"){if(!File.Exists(oldPath)||File.Exists(newPath)||File.ReadAllText(part)!="original part bytes"||File.ReadAllText(drawing)!="external drawing change")throw new Exception("Unmodified external edit overwritten during rollback");}
   else if(!File.Exists(oldPath)||File.Exists(newPath)||File.ReadAllText(part)!="original part bytes"||File.ReadAllText(drawing)!="original drawing bytes")throw new Exception("Failed rename left a partial file/reference change "+mode);
   if(mode=="owned-dependent"||mode=="open-dependent")if(closes!=0||replaces!=0)throw new Exception("Rename permission/window preflight changed source files");
   if(mode=="read-only-local-dependent"&&(File.GetAttributes(part)&FileAttributes.ReadOnly)==0)throw new Exception("Dependent read-only attribute not restored");
   if(mode=="embedded-virtual"&&File.ReadAllText(virtualPath)!="embedded original bytes")throw new Exception("Embedded content changed during root rename");
   if(mode!="concurrent-edit"&&Directory.Exists(recovery)&&Directory.GetFiles(recovery,"*",SearchOption.AllDirectories).Length!=0)throw new Exception("Completed rename left recovery garbage");
   foreach(var file in Directory.GetFiles(folder,"*",SearchOption.AllDirectories))File.SetAttributes(file,FileAttributes.Normal);
   Directory.Delete(folder,true);recoveryField.SetValue(null,previousRecovery);
   Console.WriteLine("PASS: root rename preserves bytes/configuration and updates exact context/drawing references "+mode);
  }
 }
 sealed class LifecycleControl:Control{public void RemoveHandle()=>DestroyHandle();}
 static void ReadOnlyOpenScenario()
 {
  foreach(var mode in new[]{"new","active","dirty","already-read-only","refused"})
  {
   var plugin=New("PdmAddin");var appType=plugin.GetType().GetField("application",Flags).FieldType;var modelType=appType.Assembly.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true);
   var path=Path.Combine(Path.GetTempPath(),"ROOT.SLDASM");var readOnly=mode=="already-read-only";var changed=0;var opens=0;
   var model=new Proxy(modelType,call=>{
    switch(call.MethodName){case "GetPathName":return path;case "IsOpenedReadOnly":return readOnly;case "GetSaveFlag":return mode=="dirty";case "SetReadOnlyState":changed++;if(mode=="refused")return false;readOnly=(bool)call.Args[0];return true;default:throw new Exception("Unexpected model method "+call.MethodName);}
   }).GetTransparentProxy();
   SetField(plugin,"application",new Proxy(appType,call=>{
    switch(call.MethodName){case "get_ActiveDoc":return mode=="new"?null:model;case "GetDocuments":return new object[0];case "OpenDoc6":opens++;if(((int)call.Args[2]&2)==0)throw new Exception("Missing read-only open flag");call.Args[4]=0;call.Args[5]=0;readOnly=true;return model;case "ActivateDoc3":call.Args[3]=0;return model;default:throw new Exception("Unexpected SW call "+call.MethodName);}
   }).GetTransparentProxy());
   try{plugin.GetType().GetMethod("OpenOrActivateDocumentOnSolidWorksThread",Flags).Invoke(plugin,new object[]{path,2,"Default",true});if(mode=="dirty"||mode=="refused")throw new Exception("Unsafe writable open allowed");if(!readOnly)throw new Exception("Root not read-only");}
   catch(TargetInvocationException e) when((mode=="dirty"&&e.InnerException is InvalidOperationException)||(mode=="refused"&&e.InnerException is IOException)){}
   if(mode=="dirty"&&changed!=0)throw new Exception("Dirty model was changed");if(mode=="new"&&opens!=1)throw new Exception("Open not exercised");
   Console.WriteLine("PASS: Read-only total assembly open "+mode);
  }
 } static void SuppressedReadScenario()
 {
  var folder=Path.Combine(Path.GetTempPath(),"pdm-suppressed-read-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  var path=Path.Combine(folder,"SUB.SLDASM");var partPath=Path.Combine(folder,"PART.SLDPRT");File.WriteAllText(path,"assembly");File.WriteAllText(partPath,"part");
  foreach(var mode in new[]{"new","loaded","dirty","configuration","unreadable","open-failed"})
  {
   var plugin=New("PdmAddin");var appType=plugin.GetType().GetField("application",Flags).FieldType;var interop=appType.Assembly;
   var modelType=interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true);
   var componentType=interop.GetType("SolidWorks.Interop.sldworks.Component2",true);
   object part=null;Func<bool,object> component=root=>new Proxy(componentType,call=>{
    switch(call.MethodName){case "GetPathName":return root?path:partPath;case "get_Name2":return root?"SUB":"PART-1";case "get_ReferencedConfiguration":return "TP900";
     case "get_IsVirtual":case "get_IsSpeedPak":return false;case "GetSuppression":case "GetSuppression2":return 2;case "IsHidden":return false;case "GetModelDoc2":return null;
     case "GetChildren":return root?new[]{part}:new object[0];default:throw new Exception("Unexpected component mutation/read "+call.MethodName);}
   }).GetTransparentProxy();part=component(false);var rootComponent=component(true);
   var configuration=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Configuration",true),call=>{
    if(call.MethodName=="get_Name")return mode=="configuration"?"Other":"TP900";
    if(call.MethodName=="GetRootComponent3")return mode=="unreadable"?null:rootComponent;
    throw new Exception("Unexpected configuration mutation "+call.MethodName);
   }).GetTransparentProxy();
   var manager=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ConfigurationManager",true),call=>call.MethodName=="get_ActiveConfiguration"?configuration:throw new Exception(call.MethodName)).GetTransparentProxy();
   var model=new Proxy(modelType,call=>{
    switch(call.MethodName){case "GetPathName":return path;case "GetTitle":return "SUB.SLDASM";case "GetSaveFlag":return mode=="dirty";case "GetType":return 2;case "IsOpenedViewOnly":return false;
     case "get_ConfigurationManager":return manager;case "get_FeatureManager":return null;default:throw new Exception("Unexpected model mutation "+call.MethodName);}
   }).GetTransparentProxy();
   var opens=0;var closes=0;var visible=true;
   SetField(plugin,"application",new Proxy(appType,call=>{
    switch(call.MethodName){case "GetRunningCommandInfo":return null;case "GetDocuments":return mode=="loaded"||mode=="dirty"?new[]{model}:new object[0];
     case "GetDocumentVisible":return visible;case "DocumentVisible":visible=(bool)call.Args[0];return null;
     case "OpenDoc6":opens++;if(((int)call.Args[2]&2)==0||(string)call.Args[3]!="TP900"||visible)throw new Exception("Unsafe suppressed open options");return mode=="open-failed"?null:model;
     case "CloseDoc":closes++;if((string)call.Args[0]!="SUB.SLDASM")throw new Exception("Closed wrong document");return null;
     default:throw new Exception("Unexpected active assembly access/mutation "+call.MethodName);}
   }).GetTransparentProxy());
   var node=New("CadTreeNode");Set(node,"FullPath",path);Set(node,"FileName","SUB.SLDASM");Set(node,"Configuration","TP900");
   try{var result=plugin.GetType().GetMethod("ReadSuppressedAssemblyStructure",Flags).Invoke(plugin,new[]{node});
    if(mode!="new"&&mode!="loaded")throw new Exception("Unsafe read succeeded "+mode);
    if(((IList)Get(result,"Children")).Count!=1)throw new Exception("Child omitted");
   }catch(TargetInvocationException e)when((mode=="dirty"||mode=="configuration"||mode=="unreadable")&&e.InnerException is InvalidOperationException||mode=="open-failed"&&e.InnerException is IOException){}
   var existing=mode=="loaded"||mode=="dirty";
   if(!visible||opens!=(existing?0:1)||closes!=(existing||mode=="open-failed"?0:1)||File.ReadAllText(path)!="assembly")throw new Exception("Suppressed document lifecycle changed user data "+mode);
   Console.WriteLine("PASS: Read suppressed local structure "+mode);
  }
 } static void PropertyCompletenessScenario()
 {
  ReferenceConfigurationPropertiesScenario();
  var interop=Type("PdmAddin").GetField("application",Flags).FieldType.Assembly;
  foreach(var mode in new[]{"valid","empty","missing-manager","partial-names","disappeared"})
  {
   object manager=mode=="missing-manager"?null:new Proxy(interop.GetType("SolidWorks.Interop.sldworks.CustomPropertyManager",true),call=>{
    if(call.MethodName=="get_Count")return mode=="empty"?0:mode=="partial-names"?2:1;
    if(call.MethodName=="GetNames")return mode=="empty"?null:new object[]{"名称"};
    if(call.MethodName=="Get6")return new ReturnMessage(mode=="disappeared"?1:2,new object[]{"名称",true,"零件","零件",true,false},6,call.LogicalCallContext,call);
    throw new Exception(call.MethodName);
   }).GetTransparentProxy();
   var values=new Dictionary<string,string>();var rejected=false;
   try{Type("PdmAddin").GetMethod("ReadPropertyManager",Flags).Invoke(null,new object[]{manager,"全局",values,true,true});}
   catch(TargetInvocationException e)when(e.InnerException is InvalidOperationException){rejected=true;}
   if(rejected!=(mode!="valid"&&mode!="empty")||mode=="valid"&&values["全局/名称"]!="零件"||mode=="empty"&&values.Count!=0)throw new Exception("Property completeness "+mode);
   Console.WriteLine("PASS: Property completeness "+mode);
  }
 } static async Task PreflightGateScenario(Form host)
 {
  var plugin=New("PdmAddin");var appType=Type("PdmAddin").GetField("application",Flags).FieldType;
  var folder=Path.Combine(Path.GetTempPath(),"pdm-preflight-gate-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  var items=Array.CreateInstance(Type("BatchOperationItem"),2);var models=new List<object>();
  for(var i=0;i<2;i++)
  {
   var path=Path.Combine(folder,"零件"+i+".SLDPRT");File.WriteAllText(path,"source");
   var node=New("CadTreeNode");Set(node,"FullPath",path);Set(node,"FileName",Path.GetFileName(path));Set(node,"Configuration","missing");Set(node,"DocumentId",Guid.NewGuid());Set(node,"Kind",Enum.ToObject(Type("CadDocumentKind"),1));items.SetValue(New("BatchOperationItem",node,0),i);
   models.Add(new Proxy(appType.Assembly.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>{
    if(call.MethodName=="GetPathName")return path;if(call.MethodName=="GetSaveFlag")return false;if(call.MethodName=="GetConfigurationByName")return null;
    throw new Exception("Unexpected native mutation "+call.MethodName);
   }).GetTransparentProxy());
  }
  SetField(plugin,"application",new Proxy(appType,call=>call.MethodName=="GetDocuments"?models.ToArray():call.MethodName=="get_ActiveDoc"?null:throw new Exception(call.MethodName)).GetTransparentProxy());
  using(var pane=(Control)New("PdmTaskPaneControl","预检测试"))
  using(var handler=new PreflightReadHandler())
  using(var client=(IDisposable)New("PdmApiClient","http://fixture.invalid/"))
  {
   host.Controls.Add(pane);pane.CreateControl();SetField(plugin,"taskPaneControl",pane);((HttpClient)Field(client,"httpClient")).Dispose();SetField(client,"httpClient",new HttpClient(handler){BaseAddress=new Uri("http://fixture.invalid/")});SetField(plugin,"apiClient",client);
   var rejected=false;
   try{await (Task)Type("PdmAddin").GetMethod("CheckInBatchAsync",Flags).Invoke(plugin,new object[]{items,Guid.NewGuid(),"test",null,CancellationToken.None,null,null,null,null});}
   catch(InvalidOperationException e){rejected=e.Message.Contains("零件0")&&e.Message.Contains("零件1")&&e.Message.Contains("尚未上传");}
   if(!rejected||handler.Writes!=0)throw new Exception("Preflight failed to collect all issues or wrote before validation");
  }
  Console.WriteLine("PASS: Multiple invalid files are reported together before registration, checkout or upload");
 }
 static async Task ArchiveNetworkScenario()
 {
  var message=(string)Type("PdmAddin").GetMethod("ArchivePreflightError",Flags).Invoke(null,new object[]{new HttpRequestException("connection refused")});
  if(!message.Contains("服务器")||message.Contains("保存文件"))throw new Exception("Server connection failure was misreported as a CAD read/save failure");
  foreach(var mode in new[]{"connection","timeout","502","503","504","get-502","get-503","get-504","cancelled"})
  using(var cancellation=new CancellationTokenSource())
  using(var handler=new ArchiveNetworkHandler(mode,cancellation))
  using(var client=(IDisposable)New("PdmApiClient","http://fixture.invalid/"))
  {
   ((HttpClient)Field(client,"httpClient")).Dispose();SetField(client,"httpClient",new HttpClient(handler){BaseAddress=new Uri("http://fixture.invalid/")});
   var plugin=New("PdmAddin");SetField(plugin,"apiClient",client);
   var items=Array.CreateInstance(Type("BatchOperationItem"),2);
   for(var i=0;i<2;i++){var node=New("CadTreeNode");Set(node,"DocumentId",Guid.NewGuid());Set(node,"FileName","PART"+i+".SLDPRT");Set(node,"FullPath",Path.Combine(Path.GetTempPath(),"NETWORK-PART"+i+".SLDPRT"));Set(node,"Revision","W1");Set(node,"CurrentRevision","W1");Set(node,"Kind",Enum.ToObject(Type("CadDocumentKind"),1));items.SetValue(New("BatchOperationItem",node,0),i);}
   var rejected=false;
   try{await (Task)Type("PdmAddin").GetMethod("PreflightBatchCheckInItemsAsync",Flags).Invoke(plugin,new object[]{items,Guid.NewGuid(),null,null,null,new HashSet<string>(),null,cancellation.Token,Activator.CreateInstance(typeof(List<>).MakeGenericType(Type("BatchOperationItem"))),new List<string>(),null,null,false,null});}
   catch(OperationCanceledException)when(mode=="cancelled"&&cancellation.IsCancellationRequested){rejected=true;}
   catch(InvalidOperationException error)when(mode!="cancelled"){rejected=error.Message.Contains("服务器")&&error.Message.Contains("尚未上传")&&!error.Message.Contains("保存文件");}
   if(!rejected||handler.Preflights!=(mode.StartsWith("get-")?0:1)||handler.Reads!=1||handler.Uploads!=0)throw new Exception("Server outage did not stop the batch before later requests/uploads: "+mode);
   Console.WriteLine("PASS: archive preflight stops on first "+mode+" and preserves cancellation semantics");
  }
  var local=(string)Type("PdmAddin").GetMethod("ArchivePreflightError",Flags).Invoke(null,new object[]{new IOException("file locked")});
  if(!local.Contains("本地文件")||local.Contains("服务器"))throw new Exception("Local file failure was mislabeled as server failure");
 }
 sealed class ArchiveNetworkHandler:HttpMessageHandler
 {
  readonly string mode;readonly CancellationTokenSource cancellation;public int Preflights,Reads,Uploads;
  public ArchiveNetworkHandler(string mode,CancellationTokenSource cancellation){this.mode=mode;this.cancellation=cancellation;}
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
  {
   if(request.Method==HttpMethod.Get){Reads++;return Task.FromResult(new HttpResponseMessage(mode.StartsWith("get-")?(HttpStatusCode)int.Parse(mode.Substring(4)):HttpStatusCode.OK){Content=new StringContent(mode.StartsWith("get-")?"<html>proxy unavailable</html>":"[]")});}
   if(!request.RequestUri.AbsolutePath.EndsWith("/checkin/preflight")){Uploads++;throw new Exception("Unexpected archive write");}
   Preflights++;
   if(mode=="connection")throw new HttpRequestException("connection refused",new WebException("unavailable"));
   if(mode=="timeout")throw new TaskCanceledException("HTTP timeout");
   if(mode=="cancelled"){cancellation.Cancel();throw new OperationCanceledException(cancellation.Token);}
   return Task.FromResult(new HttpResponseMessage((HttpStatusCode)int.Parse(mode)){Content=new StringContent("<html>proxy unavailable</html>")});
  }
 }
 sealed class PreflightReadHandler:HttpMessageHandler
 {
  public int Writes;
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
  {if(request.Method!=HttpMethod.Get){Writes++;throw new Exception("Unexpected write "+request.RequestUri);}return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound){Content=new StringContent("{}")});}
 }
 static async Task LatePreparationGate(Form host)
 {
  var plugin=New("PdmAddin");var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var interop=appType.Assembly;
  var folder=Path.Combine(Path.GetTempPath(),"pdm-late-copy-gate-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  var journal=Type("ArchiveBatchJournal").GetField("directory",Flags);var oldJournal=journal.GetValue(null);journal.SetValue(null,Path.Combine(folder,"batch-journal"));
  var session=(Guid)Field(plugin,"checkoutSessionId");SetField(plugin,"authenticatedUsername","tester");
  var items=Array.CreateInstance(Type("BatchOperationItem"),2);var models=new List<object>();var dirty=false;
  var manager=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.CustomPropertyManager",true),call=>call.MethodName=="get_Count"?0:call.MethodName=="GetNames"?null:throw new Exception(call.MethodName)).GetTransparentProxy();
  var extension=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true),call=>call.MethodName=="get_CustomPropertyManager"?manager:throw new Exception("Unexpected native mutation "+call.MethodName)).GetTransparentProxy();
  var configuration=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Configuration",true),call=>call.MethodName=="get_Name"?"默认":throw new Exception(call.MethodName)).GetTransparentProxy();
  for(var i=0;i<2;i++)
  {
   var path=Path.Combine(folder,i==0?"FIRST.SLDPRT":"SECOND.SLDPRT");File.WriteAllText(path,"saved geometry");
   var node=New("CadTreeNode");Set(node,"FullPath",path);Set(node,"FileName",Path.GetFileName(path));Set(node,"Configuration","默认");Set(node,"DocumentId",Guid.NewGuid());Set(node,"Kind",Enum.ToObject(Type("CadDocumentKind"),1));Set(node,"Revision","W1");Set(node,"CurrentRevision","W1");Set(node,"CheckedOutBy","tester");Set(node,"CheckoutSessionId",session);items.SetValue(New("BatchOperationItem",node,0),i);
   models.Add(new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetPathName"?path:call.MethodName=="GetSaveFlag"?dirty:call.MethodName=="IsOpenedReadOnly"?false:call.MethodName=="GetConfigurationByName"?configuration:call.MethodName=="get_Extension"?extension:throw new Exception("Unexpected native mutation "+call.MethodName)).GetTransparentProxy());
  }
  SetField(plugin,"application",new Proxy(appType,call=>call.MethodName=="GetDocuments"?models.ToArray():call.MethodName=="get_ActiveDoc"?null:throw new Exception(call.MethodName)).GetTransparentProxy());
  using(var pane=(Control)New("PdmTaskPaneControl","上传前整批检查"))
  using(var handler=new PreparationHandler())
  using(var client=(IDisposable)New("PdmApiClient","http://fixture.invalid/"))
  {
   host.Controls.Add(pane);pane.CreateControl();SetField(plugin,"taskPaneControl",pane);((HttpClient)Field(client,"httpClient")).Dispose();SetField(client,"httpClient",new HttpClient(handler){BaseAddress=new Uri("http://fixture.invalid/")});SetField(plugin,"apiClient",client);
   Action<int,int,string,string> report=(index,total,file,stage)=>{if(file=="SECOND.SLDPRT"&&stage.Contains("准备上传副本"))dirty=true;};
   var rejected=false;
   try{await (Task)Type("PdmAddin").GetMethod("CheckInBatchAsync",Flags).Invoke(plugin,new object[]{items,Guid.NewGuid(),"test",report,CancellationToken.None,null,null,null,null});}
   catch(InvalidOperationException e){rejected=e.Message.Contains("SECOND.SLDPRT")&&e.Message.Contains("尚未上传");}
   if(!rejected||handler.Writes!=0||!dirty||File.ReadAllText(Path.Combine(folder,"FIRST.SLDPRT"))!="saved geometry")throw new Exception("Late native preparation failure uploaded or cleared changes");
  }
  journal.SetValue(null,oldJournal);
  Console.WriteLine("PASS: A later native preparation failure blocks every upload and preserves unsaved flags/source files");
 }
 sealed class PreparationHandler:HttpMessageHandler
 {
  public int Writes;
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
  {if(request.Method!=HttpMethod.Get){Writes++;throw new Exception("Unexpected write "+request.RequestUri);}return Task.FromResult(new HttpResponseMessage(request.RequestUri.AbsolutePath.EndsWith("/versions")?HttpStatusCode.OK:HttpStatusCode.NotFound){Content=new StringContent(request.RequestUri.AbsolutePath.EndsWith("/versions")?"[]":"{}")});}
 }
 static void DrawingSaveGate()
 {
  var plugin=New("PdmAddin");var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var interop=appType.Assembly;
  var path=Path.Combine(Path.GetTempPath(),"LINKED.SLDPRT");var dirty=false;
  var model=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetPathName"?path:call.MethodName=="GetSaveFlag"?dirty:throw new Exception("Unexpected model mutation "+call.MethodName)).GetTransparentProxy();
  SetField(plugin,"application",new Proxy(appType,call=>call.MethodName=="GetDocuments"?new[]{model}:throw new Exception(call.MethodName)).GetTransparentProxy());
  var drawing=New("CadTreeNode");Set(drawing,"FileName","LINKED.SLDDRW");var reference=New("CadTreeNode");Set(reference,"FullPath",path);Set(reference,"FileName","LINKED.SLDPRT");Set(reference,"Configuration","D14");((IList)Get(drawing,"ReferencedModels")).Add(reference);
  var method=Type("PdmAddin").GetMethod("ValidateDrawingModelsSaved",Flags);method.Invoke(plugin,new object[]{drawing,new Dictionary<string,bool>{{path,false}}});
  dirty=true;
  method.Invoke(plugin,new object[]{drawing,new Dictionary<string,bool>{{path,false}}});
  if(!dirty)throw new Exception("Reference-only model edits were cleared");
  Console.WriteLine("PASS: New drawing can reference a stored model without clearing its unsaved in-memory state");
 }
 static void ControlledReferenceScenario(bool pathsDisabled=false)
 {
  if(!pathsDisabled){ImportedControlledReferences();StoredImportControlledReferences();NativeImportFeatureOwnership();}
  var interop=Type("PdmAddin").GetField("application",Flags).FieldType.Assembly;
  var folder=Path.Combine(Path.GetTempPath(),"pdm-controlled-ref-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  var path=Path.Combine(folder,"PART.SLDPRT");var old=Path.Combine(folder,"legacy","PART.SLDPRT");Directory.CreateDirectory(Path.GetDirectoryName(old));File.WriteAllText(old,"uncontrolled");
  foreach(var mode in new[]{"loaded-correct","suppressed","lightweight","loaded-wrong","suppressed-loaded-wrong","normal-unloaded","corrupt","missing"})
  {
   File.WriteAllText(path,"controlled");string hash;using(var sha=SHA256.Create())using(var stream=File.OpenRead(path))hash=BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","");
   var file=New("ControlledOpenFileDto");Set(file,"FileName","PART.SLDPRT");Set(file,"RelativePath","PART.SLDPRT");Set(file,"FileLength",new FileInfo(path).Length);Set(file,"Sha256",hash);
   var manifest=New("ControlledOpenManifestDto");var files=(IList)Activator.CreateInstance(Property(manifest,"Files").PropertyType);files.Add(file);Set(manifest,"Files",files);
   var loaded=mode=="loaded-correct"||mode=="loaded-wrong"||mode=="suppressed-loaded-wrong";
   var model=loaded?new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetPathName"?(mode=="loaded-correct"?path:old):throw new Exception(call.MethodName)).GetTransparentProxy():null;
   var component=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Component2",true),call=>{
    switch(call.MethodName){case "GetPathName":return old;case "GetModelDoc2":return model;case "GetSuppression":return mode=="lightweight"?1:mode=="normal-unloaded"?2:0;default:throw new Exception(call.MethodName);}
   }).GetTransparentProxy();
   var root=new AssemblyProxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetType"?2:call.MethodName=="GetComponents"?new[]{component,component}:throw new Exception(call.MethodName)).GetTransparentProxy();
   if(mode=="corrupt")File.WriteAllText(path,"tampered");if(mode=="missing")File.Delete(path);
   var rejected=false;
   try{Type("PdmAddin").GetMethod("ValidateHistoricalControlledOpenReferences",Flags).Invoke(null,new object[]{root,Path.Combine(folder,"ROOT.SLDASM"),manifest,null,null});}
   catch(TargetInvocationException e)when(e.InnerException is InvalidOperationException){rejected=true;}
   var expectedRejection=mode=="corrupt"||mode=="missing"||!pathsDisabled&&(mode=="loaded-wrong"||mode=="suppressed-loaded-wrong");
   if(rejected!=expectedRejection)throw new Exception("Wrong controlled reference outcome "+mode);
   if(mode=="loaded-correct"||mode=="loaded-wrong")
   {
    var app=new Proxy(Type("PdmAddin").GetField("application",Flags).FieldType,call=>call.MethodName=="GetType"?Type("PdmAddin").GetField("application",Flags).FieldType:throw new Exception("Unexpected application access "+call.MethodName)).GetTransparentProxy();
    var scanner=New("SolidWorksReferenceTreeScanner",app);var resolved=(string)Type("SolidWorksReferenceTreeScanner").GetMethod("ResolveComponentPath",Flags).Invoke(scanner,new object[]{component,old,null,null});
    if(resolved!=(mode=="loaded-correct"?path:old))throw new Exception("Scanner ignored actual loaded model path");
   }
   Console.WriteLine("PASS: Controlled reference validation "+mode+" F20-disabled="+pathsDisabled);
  }
 }
 static void ImportedControlledReferences()
 {
  var interop=Type("PdmAddin").GetField("application",Flags).FieldType.Assembly;
  var folder=Path.Combine(Path.GetTempPath(),"pdm-import-open-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  var cacheDirectory=Path.Combine(Path.GetTempPath(),"swx-open-"+Guid.NewGuid().ToString("N"),"IC~~");Directory.CreateDirectory(cacheDirectory);
  var native=Path.Combine(cacheDirectory,"source.stp.SLDPRT");var source=Path.Combine(folder,"source.stp");
  foreach(var mode in new[]{"correct","outside-workspace","corrupt","missing","unknown-source"})
  {
   File.WriteAllText(source,"original STEP bytes");var hash=(string)Type("PdmAddin").GetMethod("ComputeFileHash",Flags).Invoke(null,new object[]{source});var length=new FileInfo(source).Length;
   var model=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetPathName"?native:throw new Exception(call.MethodName)).GetTransparentProxy();
   var component=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Component2",true),call=>{
    switch(call.MethodName){case "GetParent":return null;case "get_Name2":return "import-1";case "GetPathName":return native;case "GetModelDoc2":return model;case "GetImportedPath":return mode=="outside-workspace"?Path.Combine(folder,"outside","source.stp"):mode=="unknown-source"?Path.Combine(folder,"unknown.stp"):source;default:throw new Exception(call.MethodName);}
   }).GetTransparentProxy();
   var root=new AssemblyProxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetType"?2:call.MethodName=="GetPathName"?Path.Combine(folder,"ROOT.SLDASM"):call.MethodName=="GetComponents"?new[]{component}:throw new Exception(call.MethodName)).GetTransparentProxy();
   var manifest=New("ControlledOpenManifestDto");var files=(IList)Activator.CreateInstance(Property(manifest,"Files").PropertyType);var file=New("ControlledOpenFileDto");
   Set(file,"FileName","source.stp");Set(file,"RelativePath","source.stp");Set(file,"Sha256",hash);Set(file,"FileLength",length);files.Add(file);Set(manifest,"Files",files);
   if(mode=="corrupt")File.WriteAllText(source,"changed original");if(mode=="missing")File.Delete(source);
   var rejected=false;try{Type("PdmAddin").GetMethod("ValidateHistoricalControlledOpenReferences",Flags).Invoke(null,new object[]{root,Path.Combine(folder,"ROOT.SLDASM"),manifest,null,null});}catch(TargetInvocationException e)when(e.InnerException is InvalidOperationException){rejected=true;}
   if(rejected!=(mode!="correct"))throw new Exception("Imported STEP controlled-open mismatch "+mode);
   Console.WriteLine("PASS: imported STEP controlled-open "+mode);
  }
  Directory.Delete(folder,true);Directory.Delete(cacheDirectory);Directory.Delete(Path.GetDirectoryName(cacheDirectory));
 }
 static void StoredImportControlledReferences()
 {
  var interop=Type("PdmAddin").GetField("application",Flags).FieldType.Assembly;
  var folder=Path.Combine(Path.GetTempPath(),"pdm-stored-import-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  var cacheDirectory=Path.Combine(Path.GetTempPath(),"swx-stored-"+Guid.NewGuid().ToString("N"),"IC~~");Directory.CreateDirectory(cacheDirectory);
  var native=Path.Combine(cacheDirectory,"source.STEP.SLDPRT");var owner=Path.Combine(folder,"OWNER.SLDASM");var oldSource=Path.Combine(folder,"missing-original.STEP");
  try{foreach(var mode in new[]{"native-container","outside-source-record","corrupt-owner","unverified-cache","missing-owner"})
  {
   File.WriteAllText(owner,"persisted native geometry");var hash=(string)Type("PdmAddin").GetMethod("ComputeFileHash",Flags).Invoke(null,new object[]{owner});var length=new FileInfo(owner).Length;
   var pack=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.PackAndGo",true),call=>{
    if(call.MethodName.StartsWith("set_"))return null;
    if(call.MethodName=="GetDocumentNames"){var output=(object[])call.Args.Clone();output[0]=mode=="unverified-cache"?new[]{owner,native}:new[]{owner};return new ReturnMessage(true,output,output.Length,call.LogicalCallContext,call);}
    throw new Exception(call.MethodName);
   }).GetTransparentProxy();
   var extension=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true),call=>call.MethodName=="GetPackAndGo"?pack:call.MethodName=="ListExternalFileReferences2"?null:throw new Exception(call.MethodName)).GetTransparentProxy();
   var model=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetPathName"?native:call.MethodName=="GetType"?1:call.MethodName=="get_Extension"?extension:call.MethodName=="GetEquationMgr"||call.MethodName=="GetDesignTable"?null:throw new Exception(call.MethodName)).GetTransparentProxy();
   var component=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Component2",true),call=>{
     switch(call.MethodName){case "get_IsVirtual":return false;case "GetParent":return null;case "GetPathName":return native;case "GetModelDoc2":return model;case "get_Name2":return "import-1";case "GetImportedPath":return mode=="outside-source-record"?@"Z:\history\source.STEP":oldSource;default:throw new Exception(call.MethodName);}
   }).GetTransparentProxy();
   var root=new AssemblyProxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetType"?2:call.MethodName=="GetComponents"?new[]{component,component}:call.MethodName=="GetPathName"?owner:call.MethodName=="FeatureByName"?null:call.MethodName=="GetTitle"?Path.GetFileName(owner):call.MethodName=="get_Extension"?extension:call.MethodName=="GetEquationMgr"||call.MethodName=="GetDesignTable"?null:throw new Exception(call.MethodName)).GetTransparentProxy();
   var manifest=New("ControlledOpenManifestDto");var files=(IList)Activator.CreateInstance(Property(manifest,"Files").PropertyType);var file=New("ControlledOpenFileDto");
   Set(file,"FileName","OWNER.SLDASM");Set(file,"RelativePath","OWNER.SLDASM");Set(file,"Sha256",hash);Set(file,"FileLength",length);files.Add(file);Set(manifest,"Files",files);
   var ownerApp=new Proxy(Type("PdmAddin").GetField("application",Flags).FieldType,call=>call.MethodName=="get_ActiveDoc"||call.MethodName=="ActivateDoc3"?root:throw new Exception("Unexpected native write "+call.MethodName)).GetTransparentProxy();
   if(mode=="corrupt-owner")File.WriteAllText(owner,"tampered native geometry");if(mode=="missing-owner")File.Delete(owner);
   var rejected=false;try{Type("PdmAddin").GetMethod("ValidateHistoricalControlledOpenReferences",Flags).Invoke(null,new object[]{root,Path.Combine(folder,"ROOT.SLDASM"),manifest,ownerApp,null});}catch(TargetInvocationException e)when(e.InnerException is InvalidOperationException){rejected=true;}
   if(rejected!=(mode!="native-container"&&mode!="outside-source-record"))throw new Exception("Native import owner validation mismatch "+mode);
   Console.WriteLine("PASS: persisted imported hierarchy validates native owner, not historical STEP path "+mode);
  }}finally{Directory.Delete(folder,true);Directory.Delete(cacheDirectory);Directory.Delete(Path.GetDirectoryName(cacheDirectory));}
 }
 static void NativeImportFeatureOwnership()
 {
  var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var interop=appType.Assembly;
  var folder=Path.Combine(Path.GetTempPath(),"pdm-native-import-feature-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  var cacheFolder=Path.Combine(Path.GetTempPath(),"swx"+Guid.NewGuid().ToString("N"),"IC~~");Directory.CreateDirectory(cacheFolder);
  var owner=Path.Combine(folder,"OWNER.SLDASM");var cache=Path.Combine(cacheFolder,"STEP.SLDASM");
  try{foreach(var mode in new[]{"native-feature","inactive-parent","wrong-feature-name","not-imported","no-feature","missing-owner"})
  {
   File.WriteAllText(owner,"persisted native data");var packReads=0;object root=null;
   object Model(string path)=>new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetPathName"?path:throw new Exception("Unexpected model mutation "+call.MethodName)).GetTransparentProxy();
   var model=Model(cache);
   var component=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Component2",true),call=>{
    switch(call.MethodName){case "GetPathName":return cache;case "GetModelDoc2":return model;case "GetParent":return null;case "get_Name2":return "STEP-1";case "GetImportedPath":return @"Z:\missing-history\source.STEP";case "GetID":return 7;default:throw new Exception("Unexpected component mutation "+call.MethodName);}
   }).GetTransparentProxy();
   var feature=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Feature",true),call=>call.MethodName=="get_Name"?(mode=="wrong-feature-name"?"OTHER-1":"STEP-1"):call.MethodName=="get_Is3DInterconnectFeature"?mode!="not-imported":call.MethodName=="GetSpecificFeature2"&&mode=="inactive-parent"?null:throw new Exception("Unexpected feature mutation "+call.MethodName)).GetTransparentProxy();
   var pack=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.PackAndGo",true),call=>{
    if(call.MethodName.StartsWith("set_"))return null;if(call.MethodName!="GetDocumentNames")throw new Exception(call.MethodName);
    packReads++;var output=(object[])call.Args.Clone();output[0]=new[]{owner,cache};return new ReturnMessage(true,output,output.Length,call.LogicalCallContext,call);
   }).GetTransparentProxy();
   var extension=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true),call=>call.MethodName=="GetPackAndGo"?pack:throw new Exception(call.MethodName)).GetTransparentProxy();
   root=new AssemblyProxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetType"?2:call.MethodName=="GetPathName"?owner:call.MethodName=="GetTitle"?"OWNER.SLDASM":call.MethodName=="FeatureByName"?(mode=="no-feature"?null:feature):call.MethodName=="get_Extension"?extension:throw new Exception(call.MethodName)).GetTransparentProxy();
   var app=new Proxy(appType,call=>call.MethodName=="GetType"?appType:call.MethodName=="get_ActiveDoc"||call.MethodName=="ActivateDoc3"?root:throw new Exception("Unexpected native write "+call.MethodName)).GetTransparentProxy();
   if(mode=="missing-owner")File.Delete(owner);
   var storage=New("ImportedComponentStorage",app);var actual=(string)Type("ImportedComponentStorage").GetMethod("FindOwner",Flags).Invoke(storage,new[]{component,root});
   if((actual==owner)!=(mode=="native-feature"||mode=="inactive-parent"))throw new Exception("Native import identity proof mismatch "+mode);
   if(packReads!=(mode=="native-feature"||mode=="inactive-parent"||mode=="missing-owner"?0:1))throw new Exception("Unexpected pack dependency "+mode);
   if(File.Exists(owner)&&File.ReadAllText(owner)!="persisted native data")throw new Exception("Owner data changed");
   Console.WriteLine("PASS: native import feature proves storage despite listed IC cache; mismatched identities stay blocked "+mode);
  }}finally{Directory.Delete(folder,true);Directory.Delete(cacheFolder);Directory.Delete(Path.GetDirectoryName(cacheFolder));}
 }
 static void SearchScopeScenario()
 {
  var appType=Type("PdmAddin").GetField("application",Flags).FieldType;
  foreach(var mode in new[]{"success","open-error","set-error"})
  {
   var cwd="C:\\original";var folders="C:\\library;D:\\parts";var enabled=false;var refused=false;
   var app=new Proxy(appType,call=>{
    switch(call.MethodName){case "GetType":return appType;case "GetCurrentWorkingDirectory":return cwd;case "GetSearchFolders":return folders;case "GetUserPreferenceToggle":return enabled;
     case "SetCurrentWorkingDirectory":cwd=(string)call.Args[0];return true;
     case "SetSearchFolders":if(mode=="set-error"&&!refused){refused=true;return false;}folders=(string)call.Args[1];return true;
     case "SetUserPreferenceToggle":enabled=(bool)call.Args[1];return null;default:throw new Exception(call.MethodName);}
   }).GetTransparentProxy();
   var manifest=New("ControlledOpenManifestDto");var files=(IList)Activator.CreateInstance(Property(manifest,"Files").PropertyType);var file=New("ControlledOpenFileDto");Set(file,"FileName","PART.SLDPRT");files.Add(file);Set(manifest,"Files",files);
   try{using(var scope=(IDisposable)New("ControlledReferenceSearchScope",app,"C:\\controlled\\ROOT.SLDASM",manifest))
    {if(cwd!="C:\\controlled"||mode!="set-error"&&folders!="C:\\controlled"||!enabled)throw new Exception("Controlled search not applied");if(mode=="open-error")throw new IOException("simulated open failure");}}
   catch(IOException)when(mode=="open-error"){}
   catch(TargetInvocationException e)when(mode=="set-error"&&e.InnerException is InvalidOperationException){}
   if(cwd!="C:\\original"||folders!="C:\\library;D:\\parts"||enabled)throw new Exception("User search settings not restored "+mode);
   Console.WriteLine("PASS: Controlled search scope restores settings "+mode);
  }
 }
 static void ControlledScannerScenario()
 {
  var folder=Path.Combine(Path.GetTempPath(),"pdm-scan-binding-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  var rootPath=Path.Combine(folder,"ROOT.SLDASM");var partPath=Path.Combine(folder,"PART.SLDPRT");var old=Path.Combine(folder,"legacy","PART.SLDPRT");Directory.CreateDirectory(Path.GetDirectoryName(old));File.WriteAllText(rootPath,"root");File.WriteAllText(partPath,"part");File.WriteAllText(old,"legacy");
  var identity=Type("PdmDocumentIdentityStore");var rootResolver=identity.GetField("workspaceRootResolver",Flags);var binding=identity.GetField("bindingDirectory",Flags);
  var originalRoot=rootResolver.GetValue(null);var originalBinding=binding.GetValue(null);
  try
  {
   rootResolver.SetValue(null,new Func<string>(()=>folder));binding.SetValue(null,Path.Combine(folder,"bindings"));var project=Guid.NewGuid();
   identity.GetMethod("TryWriteControlledVersion",Flags).Invoke(null,new object[]{rootPath,Guid.NewGuid(),project,Guid.NewGuid(),"W1","hash",4L});
   var appType=Type("PdmAddin").GetField("application",Flags).FieldType;
   var app=new Proxy(appType,call=>call.MethodName=="GetType"?appType:throw new Exception(call.MethodName)).GetTransparentProxy();
   var model=new Proxy(appType.Assembly.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetPathName"?rootPath:throw new Exception(call.MethodName)).GetTransparentProxy();
   var component=new Proxy(appType.Assembly.GetType("SolidWorks.Interop.sldworks.Component2",true),call=>call.MethodName=="GetPathName"?old:call.MethodName=="GetModelDoc2"?null:throw new Exception(call.MethodName)).GetTransparentProxy();
   var scanner=New("SolidWorksReferenceTreeScanner",app);SetField(scanner,"activeDocumentDirectory",folder);SetField(scanner,"scannedModel",model);
   foreach(var sameProject in new[]{true,false})
   {
    identity.GetMethod("TryWriteControlledVersion",Flags).Invoke(null,new object[]{partPath,Guid.NewGuid(),sameProject?project:Guid.NewGuid(),Guid.NewGuid(),"W1","hash",4L});
    var actual=(string)Type("SolidWorksReferenceTreeScanner").GetMethod("ResolveComponentPath",Flags).Invoke(scanner,new object[]{component,old,null,null});
    if(actual!=(sameProject?partPath:old))throw new Exception("Unloaded controlled reference binding mismatch");
    Console.WriteLine("PASS: Scanner trusts bound same-project copy only; sameProject="+sameProject);
   }
  }
  finally{rootResolver.SetValue(null,originalRoot);binding.SetValue(null,originalBinding);}
 }
 sealed class AssemblyProxy:RealProxy,IRemotingTypeInfo
 {
  readonly Func<IMethodCallMessage,object> callback;
  readonly bool viewOnly;
  public AssemblyProxy(System.Type type,Func<IMethodCallMessage,object> callback,bool viewOnly=false):base(type){this.callback=callback;this.viewOnly=viewOnly;}
  public string TypeName{get;set;}
  public bool CanCastTo(System.Type type,object value)=>type.Namespace=="SolidWorks.Interop.sldworks";
  public override IMessage Invoke(IMessage message){var call=(IMethodCallMessage)message;try{var result=call.MethodName=="IsOpenedViewOnly"?viewOnly:callback(call);return result as IMessage??new ReturnMessage(result,call.Args,call.ArgCount,call.LogicalCallContext,call);}catch(Exception e){return new ReturnMessage(e,call);}}
 }
 static void DiagnosticTabScenario(Form host)
 {
  host.ClientSize=new System.Drawing.Size(460,820);
  using(var pane=(Control)New("PdmTaskPaneControl","日志测试版本"))
  {
   host.Controls.Add(pane);pane.CreateControl();
   pane.GetType().GetMethod("SetWorkspaceOperationState",Flags).Invoke(pane,new object[]{true,"正在准备存档"});
   pane.GetType().GetMethod("SetWorkspaceOperationProgress",Flags).Invoke(pane,new object[]{"正在读取测试零件属性",1,3});
   var tabs=(TabControl)Field(pane,"tabs");var log=(TabPage)Field(pane,"diagnosticsTab");tabs.SelectedTab=log;
   if(!tabs.Enabled||!log.Enabled||((TabPage)Field(pane,"structureTab")).Enabled)throw new Exception("Operation tab gating incorrect");
   var viewer=log.Controls[0];viewer.GetType().GetMethod("RefreshLog",Flags).Invoke(viewer,new object[]{true});
   var content=(TextBox)Field(viewer,"content");if(!content.Text.Contains("正在读取测试零件属性"))throw new Exception("Live log not visible");
   pane.GetType().GetMethod("SetWorkspaceOperationState",Flags).Invoke(pane,new object[]{false,""});
   using(var bitmap=new System.Drawing.Bitmap(pane.Width,pane.Height)){pane.DrawToBitmap(bitmap,pane.ClientRectangle);bitmap.Save(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"diagnostic-tab.png"));}
   Console.WriteLine("PASS: Log tab remains usable during operations and shows Chinese progress");
  }
 }
 static void DrawingArchiveVisibility()
 {
  foreach(var initial in new[]{false,true}) foreach(var fail in new[]{false,true})
  {
   var plugin=New("PdmAddin");var appType=plugin.GetType().GetField("application",Flags).FieldType;var visible=initial;var opens=0;
   var modelType=appType.Assembly.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true);
   var model=new Proxy(modelType,call=>throw new Exception("Unexpected drawing call "+call.MethodName)).GetTransparentProxy();
   SetField(plugin,"application",new Proxy(appType,call=>{
    if(call.MethodName=="GetDocumentVisible")return visible;
    if(call.MethodName=="DocumentVisible"){visible=(bool)call.Args[0];return null;}
    if(call.MethodName=="OpenDoc6"){
     if(!visible || (int)call.Args[1]!=3 || ((int)call.Args[2]&2)==0)throw new Exception("Drawing lacks display data or readonly protection");
     opens++;if(fail)throw new IOException("模拟加载失败");call.Args[4]=0;call.Args[5]=0;return model;
    }
    throw new Exception("Unexpected application call "+call.MethodName);
   }).GetTransparentProxy());
   try{plugin.GetType().GetMethod("OpenDrawingForArchive",Flags).Invoke(plugin,new object[]{"isolated.SLDDRW"});if(fail)throw new Exception("Expected failure");}
   catch(TargetInvocationException error){if(!fail || !(error.InnerException is IOException))throw;}
   if(visible!=initial || opens!=1)throw new Exception("Drawing visibility not restored");
  }
  Console.WriteLine("PASS: Drawing archive generates display data, remains readonly and restores visibility on success/failure");
 }
 static void CenteringScenario()
 {
  DrawingArchiveVisibility();
  var method=Type("DialogWindowSizing").GetMethod("CenteredBounds",Flags);
  foreach(var area in new[]{new System.Drawing.Rectangle(0,0,1920,1040),new System.Drawing.Rectangle(-1920,0,1920,1040),new System.Drawing.Rectangle(1920,-1080,1280,1000)})
  foreach(var size in new[]{new System.Drawing.Size(720,460),new System.Drawing.Size(3000,2000)})
  {
   var bounds=(System.Drawing.Rectangle)method.Invoke(null,new object[]{area,size});
   if(!area.Contains(bounds)||Math.Abs((bounds.Left+bounds.Right)-(area.Left+area.Right))>1||Math.Abs((bounds.Top+bounds.Bottom)-(area.Top+area.Bottom))>1)throw new Exception("Dialog not centered or outside screen");
  }
  Console.WriteLine("PASS: Dialog centers on primary, negative-coordinate and secondary screens; oversize fits working area");
 } static void CloseReferencedScenario()
 {
  foreach(var mode in new[]{"referenced","suppressed","close-error","empty-title"})
  {
   var plugin=New("PdmAddin");var appType=plugin.GetType().GetField("application",Flags).FieldType;
   var modelType=appType.Assembly.GetType("SolidWorks.Interop.sldworks.IModelDoc2",true);var closes=0;
   var model=new Proxy(modelType,call=>call.MethodName=="GetTitle"?(mode=="empty-title"?"":"PART.SLDPRT"):throw new Exception("Unexpected model call "+call.MethodName)).GetTransparentProxy();
   SetField(plugin,"application",new Proxy(appType,call=>{
    if(call.MethodName=="GetDocuments")return new[]{model};
    if(call.MethodName!="CloseDoc")throw new Exception("Unexpected SW call "+call.MethodName);
    closes++;if(mode=="close-error")throw new InvalidOperationException("模拟关闭失败");return null;
   }).GetTransparentProxy());
   var result=(bool)plugin.GetType().GetMethod("CloseBatchOpenedDocument",Flags).Invoke(plugin,new[]{model});
   if(result!=(mode=="referenced"||mode=="suppressed")||closes!=(mode=="empty-title"?0:1))throw new Exception("Wrong referenced close outcome: "+mode);
   Console.WriteLine("PASS: Temporary read cleanup "+mode);
  }
 } static async Task EntryScenario(Form host)
 {
  var plugin=New("PdmAddin");SetField(plugin,"lifetime",new CancellationTokenSource());var nativeCalls=0;var shown=false;
  var appType=plugin.GetType().GetField("application",Flags).FieldType;
  SetField(plugin,"application",new Proxy(appType,call=>{nativeCalls++;throw new Exception("Dialog entry touched native SW: "+call.MethodName);}).GetTransparentProxy());
  var directory=Path.Combine(Path.GetTempPath(),"UPLM-dialog-entry",Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
  var root=New("CadTreeNode");var path=Path.Combine(directory,"import.SLDASM");File.WriteAllText(path,"fixture");
  Set(root,"FullPath",path);Set(root,"FileName","import.SLDASM");Set(root,"Kind",Enum.ToObject(Property(root,"Kind").PropertyType,0));SetField(plugin,"currentTree",root);
  var drawing=New("CadTreeNode");var drawingPath=Path.Combine(directory,"import.SLDDRW");File.WriteAllText(drawingPath,"drawing fixture");
  Set(drawing,"FullPath",drawingPath);Set(drawing,"FileName","import.SLDDRW");Set(drawing,"Kind",Enum.ToObject(Property(drawing,"Kind").PropertyType,2));
  ((IList)Get(root,"Children")).Add(drawing);((IList)Get(drawing,"ReferencedModels")).Add(root);
  var projects=Array.CreateInstance(Type("ProjectDto"),1);var project=New("ProjectDto");Set(project,"Id",Guid.NewGuid());Set(project,"Code","QA-ENTRY");Set(project,"Name","入口验证");projects.SetValue(project,0);SetField(plugin,"availableProjects",projects);
  var client=New("PdmApiClient","http://fixture.invalid/");((HttpClient)Field(client,"httpClient")).Dispose();SetField(client,"httpClient",new HttpClient(new PreflightReadHandler()){BaseAddress=new Uri("http://fixture.invalid/")});((HttpClient)Field(client,"httpClient")).DefaultRequestHeaders.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer","fixture");SetField(plugin,"apiClient",client);
  using(var pane=(Control)New("PdmTaskPaneControl",""))
  using(var timer=new System.Windows.Forms.Timer{Interval=25})
  {
   host.Controls.Add(pane);pane.CreateControl();SetField(plugin,"taskPaneControl",pane);
   var method=plugin.GetType().GetMethod("OpenBatchOperationDialog",Flags);var args=new object[]{null,Enum.ToObject(Type("BatchOperationKind"),1),null,false,0};
   timer.Tick+=(_,__)=>{var dialog=Application.OpenForms.Cast<Form>().FirstOrDefault(f=>f.GetType().Name=="BatchOperationDialog");if(dialog==null)return;shown=true;var area=Screen.FromControl(pane).WorkingArea;var bounds=dialog.Bounds;if(Math.Abs((bounds.Left+bounds.Right)-(area.Left+area.Right))>2||Math.Abs((bounds.Top+bounds.Bottom)-(area.Top+area.Bottom))>2)throw new Exception("Actual dialog not centered");dialog.Opacity=0;method.Invoke(plugin,args);dialog.DialogResult=DialogResult.Cancel;dialog.Close();};
   timer.Start();method.Invoke(plugin,args);var until=DateTime.UtcNow.AddSeconds(15);while((int)Field(plugin,"batchDialogInProgress")!=0&&DateTime.UtcNow<until)await Task.Delay(25);timer.Stop();
   if(!shown||nativeCalls!=0||(int)Field(plugin,"batchDialogInProgress")!=0||(int)Field(plugin,"refreshSuppressionDepth")!=0)throw new Exception("Unsafe dialog entry or unreleased gate");
  }
  ((IDisposable)client).Dispose();((CancellationTokenSource)Field(plugin,"lifetime")).Dispose();Console.WriteLine("PASS: Batch dialog opens without native calls, duplicate entry blocked, cancel releases guards");
 } static async Task Scenario(bool dirty,bool denied)
 {
  var directory=Path.Combine(Path.GetTempPath(),"UPLM-save-regression",Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
  var plugin=New("PdmAddin");var project=Guid.NewGuid();var session=(Guid)Field(plugin,"checkoutSessionId");
  SetField(plugin,"authenticatedUsername","tester");SetField(plugin,"currentProjectId",project);
  var events=new List<string>();var models=new List<Model>();var nodes=new List<object>();
  var appType=plugin.GetType().GetField("application",Flags).FieldType;
  var modelType=appType.Assembly.GetType("SolidWorks.Interop.sldworks.IModelDoc2",true);
  for(int i=0;i<2;i++)
  {
   var path=Path.Combine(directory,"assembly"+i+".SLDASM");File.WriteAllText(path,"unchanged CAD fixture");File.SetAttributes(path,FileAttributes.ReadOnly);
   var node=New("CadTreeNode");Set(node,"FullPath",path);Set(node,"FileName",Path.GetFileName(path));Set(node,"DocumentId",Guid.NewGuid());Set(node,"Kind",Enum.ToObject(Property(node,"Kind").PropertyType,0));
   models.Add(new Model(modelType,path,dirty,events,!denied));nodes.Add(node);
  }
  ((IList)Get(nodes[0],"Children")).Add(nodes[1]);SetField(plugin,"currentTree",nodes[0]);
  SetField(plugin,"application",new Proxy(appType,call=>call.MethodName=="GetDocuments"?models.Select(m=>m.GetTransparentProxy()).ToArray():call.MethodName=="GetCurrentWorkingDirectory"?directory:throw new Exception("Unexpected SW call "+call.MethodName)).GetTransparentProxy());
  var items=Array.CreateInstance(Type("BatchOperationItem"),2);for(int i=0;i<2;i++)items.SetValue(New("BatchOperationItem",nodes[i],i),i);
  using(var pane=(Control)New("PdmTaskPaneControl",""))
  using(var handler=new Handler(nodes,project,session,events,denied))
  {
   pane.CreateControl();SetField(plugin,"taskPaneControl",pane);
   var client=New("PdmApiClient","http://fixture.invalid/");((HttpClient)Field(client,"httpClient")).Dispose();
   SetField(client,"httpClient",new HttpClient(handler){BaseAddress=new Uri("http://fixture.invalid/")});SetField(plugin,"apiClient",client);
   try
   {
    await (Task)plugin.GetType().GetMethod("EnsureBatchCheckInSavedStateAsync",Flags).Invoke(plugin,new object[]{items,project,CancellationToken.None});
    if(dirty)
    {
     if(!events.SequenceEqual(new[]{"copy:assembly1.SLDASM","copy:assembly0.SLDASM"})||models.Any(m=>!m.Dirty))throw new Exception("Dirty source was saved, made writable, or not snapshotted child-first");
    }
    else if(events.Count!=0)throw new Exception("Clean no-change file unexpectedly copied or checked out");
    foreach(var model in models)if(File.ReadAllText(model.Path)!="unchanged CAD fixture"||(File.GetAttributes(model.Path)&FileAttributes.ReadOnly)==0)throw new Exception("Source bytes or readonly attribute changed");
    Console.WriteLine(dirty?"PASS: Dirty current content uses local copies; source bytes, readonly flags and permissions remain unchanged; denied="+denied:"PASS: Clean no-change files do not save, acquire permission or create versions");
   }
   finally { TreeCall(plugin,"PruneArchiveMemoryCopies",true); }
  }
  foreach(var model in models){File.SetAttributes(model.Path,FileAttributes.Normal);File.Delete(model.Path);}Directory.Delete(directory);
  if(!dirty&&!denied)await SavePropagationScenario();
  if(!dirty&&!denied)await SharedAssemblySaveScenario();
  if(!dirty&&!denied)await PreloadCancellationScenario();
  if(!dirty&&!denied)await PreloadOwnershipScenario();
 }
 static async Task PreloadCancellationScenario()
 {
  var plugin=New("PdmAddin");var appType=Type("PdmAddin").GetField("application",Flags).FieldType;
  var path=Path.Combine(Path.GetTempPath(),"PRELOAD-CANCEL.SLDASM");var reads=0;
  var document=new Proxy(appType.Assembly.GetType("SolidWorks.Interop.sldworks.IModelDoc2",true),call=>call.MethodName=="GetPathName"?path:call.MethodName=="GetSaveFlag"?false:throw new Exception(call.MethodName)).GetTransparentProxy();
  SetField(plugin,"application",new Proxy(appType,call=>{if(call.MethodName=="get_ActiveDoc")return document;if(call.MethodName=="GetDocuments"){reads++;return new[]{document};}throw new Exception("Cancelled preload reached native mutation: "+call.MethodName);}).GetTransparentProxy());
  var node=New("CadTreeNode");Set(node,"FullPath",path);Set(node,"FileName","PRELOAD-CANCEL.SLDASM");var items=Array.CreateInstance(Type("BatchOperationItem"),1);items.SetValue(New("BatchOperationItem",node,0),0);
  using(var cancellation=new CancellationTokenSource())
  {
   var cancelled=false;try{await (Task)Type("PdmAddin").GetMethod("PreloadBatchCheckInDocumentsAsync",Flags).Invoke(plugin,new object[]{items,(Action<string>)(_=>cancellation.Cancel()),cancellation.Token});}
   catch(OperationCanceledException){cancelled=true;}
   if(!cancelled||reads!=1)throw new Exception("Cancelled preload continued reading/opening a document");
  }
  Console.WriteLine("PASS: cancellation during preload progress stops before another native read or any save");
 }
 static async Task PreloadOwnershipScenario()
 {
  var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var interop=appType.Assembly;
  foreach(var mode in new[]{"wrong-path","clean-model","dirty-model","unknown-save-state","generated-drawing","editable-drawing"})
  {
   var plugin=New("PdmAddin");var path=Path.Combine(Path.GetTempPath(),"OWNED.SLDPRT");var other=Path.Combine(Path.GetTempPath(),"other","OWNED.SLDPRT");var closes=0;
   var document=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>{
    if(call.MethodName=="GetPathName")return mode=="wrong-path"?other:path;if(call.MethodName=="GetTitle")return "OWNED.SLDPRT";
    if(call.MethodName=="GetSaveFlag"){if(mode=="unknown-save-state")throw new COMException("fixture");return mode!="clean-model";}
    if(call.MethodName=="IsOpenedReadOnly")return mode!="editable-drawing";throw new Exception(call.MethodName);
   }).GetTransparentProxy();
   SetField(plugin,"application",new Proxy(appType,call=>{
    switch(call.MethodName){case "get_ActiveDoc":return null;case "GetDocuments":return new object[0];case "GetDocumentVisible":return true;case "DocumentVisible":return null;
     case "OpenDoc6":return document;case "CloseDoc":closes++;return null;default:throw new Exception(call.MethodName);}
   }).GetTransparentProxy());
   if(mode=="wrong-path")
   {
    var node=New("CadTreeNode");Set(node,"FullPath",path);Set(node,"FileName","OWNED.SLDPRT");Set(node,"Kind",Enum.ToObject(Type("CadDocumentKind"),1));
    var items=Array.CreateInstance(Type("BatchOperationItem"),1);items.SetValue(New("BatchOperationItem",node,0),0);var rejected=false;
    Set(node,"DocumentId",Guid.NewGuid());File.WriteAllText(path,"saved owned source");
    Set(node,"RequiresModelUpdate",true); // Exercise the native-open path, not the saved-file fast path.
    using(var client=(IDisposable)New("PdmApiClient","http://fixture.invalid/"))
    {
     ((HttpClient)Field(client,"httpClient")).Dispose();SetField(client,"httpClient",new HttpClient(new PreparationHandler()){BaseAddress=new Uri("http://fixture.invalid/")});SetField(plugin,"apiClient",client);
     try{await (Task)Type("PdmAddin").GetMethod("PrepareBatchCheckInFileAsync",Flags).Invoke(plugin,new object[]{node,CancellationToken.None,null,null,null,null});}
     catch(Exception e)when(e.GetType().Name=="ArchiveReadAliasConflictException" && e.Message.Contains(path) && e.Message.Contains(other)){rejected=true;}
    }
    if(!rejected)throw new Exception("Foreign document accepted during streamed preparation");
   }
   else
   {
    if(mode.Contains("drawing"))((ISet<string>)Field(plugin,"preloadedOwnedDrawings")).Add(path);
    var documents=Array.CreateInstance(interop.GetType("SolidWorks.Interop.sldworks.IModelDoc2",true),1);documents.SetValue(document,0);
    Type("PdmAddin").GetMethod("ClosePreloadedArchiveDocuments",Flags).Invoke(plugin,new object[]{documents});
   }
   if(closes!=(mode=="clean-model"||mode=="generated-drawing"?1:0))throw new Exception("Preload cleanup closed a foreign or unsaved document: "+mode);
   Console.WriteLine("PASS: archive cleanup preserves user content and ownership "+mode);
  }
 }
 static void ReferenceConfigurationPropertiesScenario()
 {
  var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var interop=appType.Assembly;
  foreach(var mode in new[]{"complete","missing","index-unavailable"})
  {
   var missing=mode=="missing";var unavailable=mode=="index-unavailable";
   var lookups=new List<string>();var path=Path.Combine(Path.GetTempPath(),"MULTI.SLDPRT");
   Func<string,object> manager=scope=>new Proxy(interop.GetType("SolidWorks.Interop.sldworks.CustomPropertyManager",true),call=>{
    if(call.MethodName=="get_Count")return 1;if(call.MethodName=="GetNames")return new object[]{"编号"};
    if(call.MethodName=="Get6")return new ReturnMessage(2,new object[]{"编号",true,scope+"-raw",scope+"-resolved",true,false},6,call.LogicalCallContext,call);
    throw new Exception("Unexpected property mutation "+call.MethodName);
   }).GetTransparentProxy();
   var extension=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true),call=>call.MethodName=="get_CustomPropertyManager"?manager((string)call.Args[0]):throw new Exception(call.MethodName)).GetTransparentProxy();
   var configuration=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Configuration",true),call=>throw new Exception("Unexpected configuration mutation "+call.MethodName)).GetTransparentProxy();
   var document=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.IModelDoc2",true),call=>{
    if(call.MethodName=="GetPathName")return path;if(call.MethodName=="GetSaveFlag")return false;if(call.MethodName=="get_Extension")return extension;
    if(call.MethodName=="GetConfigurationByName"){lookups.Add((string)call.Args[0]);return (missing||unavailable)&&(string)call.Args[0]=="Alternate"?null:configuration;}
    if(call.MethodName=="GetConfigurationNames"){if(unavailable)throw new COMException("index unavailable");return missing?new[]{"Default"}:new[]{"Default","Alternate"};}
    throw new Exception("Read-only multi-configuration validation mutated or switched the model: "+call.MethodName);
   }).GetTransparentProxy();
   var plugin=New("PdmAddin");SetField(plugin,"application",new Proxy(appType,call=>call.MethodName=="GetDocuments"?new[]{document}:throw new Exception(call.MethodName)).GetTransparentProxy());
   var node=New("CadTreeNode");Set(node,"FullPath",path);Set(node,"FileName","MULTI.SLDPRT");Set(node,"Kind",Enum.ToObject(Type("CadDocumentKind"),1));Set(node,"Configuration","Default");
   var cards=Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(Type("CadDocumentKind"),typeof(IReadOnlyList<string>)));
   var rejected=false;
   try{
    var values=(IReadOnlyDictionary<string,string>)Type("PdmAddin").GetMethod("ReadArchivePreflightProperties",Flags).Invoke(plugin,
      new object[]{node,cards,new Dictionary<string,IReadOnlyList<string>>{{path,new[]{"Default","Alternate"}}},null});
    if(!missing&&!unavailable){
     if(values["配置:Default/编号"]!="Default-resolved"||values["配置:Alternate/编号"]!="Alternate-resolved")throw new Exception("Referenced configuration properties were not retained");
     var prepared=new Dictionary<string,string>{{"配置:Default/编号","saved-primary"}};
     var merged=(IReadOnlyDictionary<string,string>)Type("PdmAddin").GetMethod("PreserveInspectedConfigurationProperties",Flags).Invoke(null,new object[]{node,prepared,values});
     if(merged["配置:Default/编号"]!="saved-primary"||merged["配置:Alternate/编号"]!="Alternate-resolved")throw new Exception("Prepared archive lost an alternate configuration or replaced freshly read primary properties");
    }
   }
   catch(TargetInvocationException e)when(missing&&e.InnerException is InvalidOperationException&&e.InnerException.Message.Contains("Alternate")){rejected=true;}
   if(rejected!=missing||!lookups.Contains("Alternate")||(!missing&&!lookups.Contains("Default")))throw new Exception("Referenced configuration was not correctly validated: "+mode);
   if(unavailable&&!(bool)Get(node,"StructureIndexPending"))throw new Exception("Unavailable configuration index lost its pending marker");
   Console.WriteLine("PASS: configuration validation preserves native data without switching/rebuilding/saving; mode="+mode);
  }
 }
 static async Task SharedAssemblySaveScenario()
 {
  var folder=Path.Combine(Path.GetTempPath(),"pdm-shared-save-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  try
  {
   var plugin=New("PdmAddin");var appType=Type("PdmAddin").GetField("application",Flags).FieldType;
   var modelType=appType.Assembly.GetType("SolidWorks.Interop.sldworks.IModelDoc2",true);var events=new List<string>();
   var names=new[]{"ROOT.SLDASM","SHARED.SLDASM","OUTER.SLDASM","INNER.SLDASM"};var models=new List<Model>();var nodes=new List<object>();
   foreach(var name in names){var path=Path.Combine(folder,name);File.WriteAllText(path,"saved source");var node=New("CadTreeNode");Set(node,"FullPath",path);Set(node,"FileName",name);Set(node,"Kind",Enum.ToObject(Type("CadDocumentKind"),0));nodes.Add(node);models.Add(new Model(modelType,path,true,events));}
   ((IList)Get(nodes[0],"Children")).Add(nodes[1]);((IList)Get(nodes[0],"Children")).Add(nodes[2]);
   ((IList)Get(nodes[2],"Children")).Add(nodes[3]);
   var repeated=New("CadTreeNode");Set(repeated,"FullPath",Get(nodes[1],"FullPath"));Set(repeated,"FileName",names[1]);Set(repeated,"Kind",Enum.ToObject(Type("CadDocumentKind"),0));((IList)Get(nodes[3],"Children")).Add(repeated);
   models[1].OnSave=()=>{models[3].Dirty=true;models[2].Dirty=true;models[0].Dirty=true;};models[3].OnSave=()=>{models[2].Dirty=true;models[0].Dirty=true;};models[2].OnSave=()=>models[0].Dirty=true;
   SetField(plugin,"currentTree",nodes[0]);SetField(plugin,"application",new Proxy(appType,call=>call.MethodName=="GetDocuments"?models.Select(model=>model.GetTransparentProxy()).ToArray():call.MethodName=="GetCurrentWorkingDirectory"?folder:throw new Exception(call.MethodName)).GetTransparentProxy());
   var items=Type("PdmAddin").GetMethod("BuildBatchOperationItems",Flags).Invoke(null,new[]{nodes[0]});
   using(var pane=(Control)New("PdmTaskPaneControl","重复子装配保存测试"))
   {
    pane.CreateControl();SetField(plugin,"taskPaneControl",pane);
    await (Task)Type("PdmAddin").GetMethod("EnsureBatchCheckInSavedStateAsync",Flags).Invoke(plugin,new object[]{items,Guid.NewGuid(),CancellationToken.None});
    if(models.Any(model=>!model.Dirty)||!events.SequenceEqual(new[]{"copy:SHARED.SLDASM","copy:INNER.SLDASM","copy:OUTER.SLDASM","copy:ROOT.SLDASM"}))throw new Exception("Shared assembly snapshots lost source state or dependency order");
    TreeCall(plugin,"PruneArchiveMemoryCopies",true);
   }
   Console.WriteLine("PASS: a shared assembly at shallow and deep occurrences is copied once before every parent, source dirty flags preserved");
  }
  finally{Directory.Delete(folder,true);}
 }
 static async Task SavePropagationScenario()
 {
  foreach(var remainsDirty in new[]{false,true})
  {
   var folder=Path.Combine(Path.GetTempPath(),"pdm-save-propagation-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
   try
   {
    var plugin=New("PdmAddin");var appType=Type("PdmAddin").GetField("application",Flags).FieldType;
    var modelType=appType.Assembly.GetType("SolidWorks.Interop.sldworks.IModelDoc2",true);var events=new List<string>();
    var names=new[]{"ROOT.SLDASM","PART.SLDPRT","PART.SLDDRW"};var models=new List<Model>();var nodes=new List<object>();
    for(var i=0;i<3;i++){var path=Path.Combine(folder,names[i]);File.WriteAllText(path,"saved source");var node=New("CadTreeNode");Set(node,"FullPath",path);Set(node,"FileName",names[i]);Set(node,"Kind",Enum.ToObject(Type("CadDocumentKind"),i));nodes.Add(node);models.Add(new Model(modelType,path,i==1,events));}
    models[1].OnSave=()=>{models[0].Dirty=true;models[2].Dirty=true;};models[0].CopyError=remainsDirty?1:0;models[0].OnSave=()=>{models[2].Dirty=true;};
    ((IList)Get(nodes[0],"Children")).Add(nodes[1]);((IList)Get(nodes[1],"Children")).Add(nodes[2]);SetField(plugin,"currentTree",nodes[0]);
    SetField(plugin,"application",new Proxy(appType,call=>call.MethodName=="GetDocuments"?models.Select(model=>model.GetTransparentProxy()).ToArray():call.MethodName=="GetCurrentWorkingDirectory"?folder:throw new Exception(call.MethodName)).GetTransparentProxy());
    var items=Array.CreateInstance(Type("BatchOperationItem"),3);for(var i=0;i<3;i++)items.SetValue(New("BatchOperationItem",nodes[i],i),i);
    using(var pane=(Control)New("PdmTaskPaneControl","保存传播测试"))
    {
     pane.CreateControl();SetField(plugin,"taskPaneControl",pane);var rejected=false;
     try{await (Task)Type("PdmAddin").GetMethod("EnsureBatchCheckInSavedStateAsync",Flags).Invoke(plugin,new object[]{items,Guid.NewGuid(),CancellationToken.None});}
     catch(InvalidOperationException)when(remainsDirty){rejected=true;}
     if(rejected!=remainsDirty||models.Any(model=>!model.Dirty)||!events.SequenceEqual(remainsDirty?new[]{"copy:PART.SLDPRT","copy:ROOT.SLDASM"}:new[]{"copy:PART.SLDPRT","copy:ROOT.SLDASM","copy:PART.SLDDRW"}))throw new Exception("Snapshot ordering lost propagated changes or ignored a failed copy");
     TreeCall(plugin,"PruneArchiveMemoryCopies",true);
     if(names.Any(name=>File.ReadAllText(Path.Combine(folder,name))!="saved source"))throw new Exception("Save-order fixture modified source bytes");
    }
    Console.WriteLine("PASS: child preparation dirties a clean parent; snapshots remain child-first, drawings last; copy-failed="+remainsDirty);
   }
   finally{Directory.Delete(folder,true);}
  }
 }
 static void VisualReferenceCycleScenario()
 {
  var folder=Path.Combine(Path.GetTempPath(),"pdm-visual-reference-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  try
  {
   var rootPath=Path.Combine(folder,"ROOT.SLDASM");var subPath=Path.Combine(folder,"SUB.SLDASM");
   File.WriteAllText(rootPath,"root");File.WriteAllText(subPath,"sub");
   var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var interop=appType.Assembly;
   var componentType=interop.GetType("SolidWorks.Interop.sldworks.Component2",true);
   Func<string,string,Func<object[]>,object> component=(name,path,children)=>new Proxy(componentType,call=>{
    switch(call.MethodName){case "get_Name2":return name;case "GetPathName":return path;case "get_ReferencedConfiguration":return "Default";
     case "get_IsVirtual":case "get_IsSpeedPak":case "IsHidden":return false;case "GetSuppression2":return 2;case "GetModelDoc2":return null;case "GetChildren":return children();default:throw new Exception("Unexpected component method "+call.MethodName);}
   }).GetTransparentProxy();
   var phantom=component("external-parent-1",rootPath,()=>new object[0]);
   var sub=component("SUB-1",subPath,()=>new object[0]);
   var root=component("ROOT",rootPath,()=>new[]{sub});
   var constants=Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(assembly.Location),"SolidWorks.Interop.swconst.dll"));
   var componentItem=Convert.ToInt32(Enum.Parse(constants.GetType("SolidWorks.Interop.swconst.swTreeControlItemType_e",true),"swFeatureManagerItem_Component"));
   Func<object,object,object,object> item=(value,child,next)=>new Proxy(interop.GetType("SolidWorks.Interop.sldworks.TreeControlItem",true),call=>{
    switch(call.MethodName){case "get_ObjectType":return value==null?0:componentItem;case "get_Object":return value;case "GetFirstChild":return child;case "GetNext":return next;default:throw new Exception(call.MethodName);}
   }).GetTransparentProxy();
   var phantomItem=item(phantom,null,null);var subItem=item(sub,phantomItem,null);var visualRoot=item(null,subItem,null);
   var featureManager=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.FeatureManager",true),call=>call.MethodName=="GetFeatureTreeRootItem2"?visualRoot:throw new Exception(call.MethodName)).GetTransparentProxy();
   var configuration=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Configuration",true),call=>call.MethodName=="get_Name"?"Default":call.MethodName=="GetRootComponent3"?root:throw new Exception(call.MethodName)).GetTransparentProxy();
   var manager=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ConfigurationManager",true),call=>call.MethodName=="get_ActiveConfiguration"?configuration:throw new Exception(call.MethodName)).GetTransparentProxy();
   var model=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>{
    switch(call.MethodName){case "GetPathName":return rootPath;case "GetType":return 2;case "GetTitle":return "ROOT.SLDASM";case "IsOpenedViewOnly":return false;case "get_ConfigurationManager":return manager;case "get_FeatureManager":return featureManager;default:throw new Exception(call.MethodName);}
   }).GetTransparentProxy();
   var app=new Proxy(appType,call=>call.MethodName=="GetType"?appType:call.MethodName=="get_Visible"?true:throw new Exception("Unexpected application mutation "+call.MethodName)).GetTransparentProxy();
   var scanner=New("SolidWorksReferenceTreeScanner",app);
   var scanned=Type("SolidWorksReferenceTreeScanner").GetMethod("ScanDocument",Flags).Invoke(scanner,new object[]{model,true});
   var direct=((IEnumerable)Get(scanned,"Children")).Cast<object>().ToArray();
   if(direct.Length!=1||((IList)Get(direct[0],"Children")).Count!=0)
    throw new Exception("FeatureManager reference node was inserted as a real child, creating ROOT -> SUB -> ROOT false cycle");
   if(File.ReadAllText(rootPath)!="root"||File.ReadAllText(subPath)!="sub")throw new Exception("Reference filtering changed source files");
   Console.WriteLine("PASS: visual external parent is not an assembly child and cannot create a false cycle");
   foreach(var mode in new[]{"visual-order","stale-visual-proxy","repeated-siblings","different-configuration","true-cycle"})
   {
    object nativeRoot=null;
    var nested=component("ROOT-CONFIG-B-1",rootPath,()=>new object[0]);
    // The native root and nested configuration have the same file, but different configurations.
    if(mode=="different-configuration")
    {
     nested=new Proxy(componentType,call=>{
      switch(call.MethodName){case "get_Name2":return "ROOT-CONFIG-B-1";case "GetPathName":return rootPath;case "get_ReferencedConfiguration":return "Config-B";
       case "get_IsVirtual":case "get_IsSpeedPak":case "IsHidden":return false;case "GetSuppression2":return 2;case "GetModelDoc2":return null;case "GetChildren":return new object[0];default:throw new Exception(call.MethodName);}
     }).GetTransparentProxy();
    }
    var first=component("SUB-1",subPath,()=>mode=="true-cycle"?new[]{nativeRoot}:mode=="different-configuration"?new[]{nested}:new object[0]);
    var second=component("SUB-2",subPath,()=>new object[0]);
    nativeRoot=component("ROOT",rootPath,()=>new[]{first,second});
    var stale=component("SUB-1",rootPath,()=>throw new Exception("Stale visual COM proxy was traversed"));
    var tree=mode=="visual-order"?item(null,item(second,null,null),null):item(null,item(mode=="stale-visual-proxy"?stale:first,null,item(second,null,null)),null);
    var fm=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.FeatureManager",true),call=>call.MethodName=="GetFeatureTreeRootItem2"?tree:throw new Exception(call.MethodName)).GetTransparentProxy();
    var config=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Configuration",true),call=>call.MethodName=="get_Name"?"Default":call.MethodName=="GetRootComponent3"?nativeRoot:throw new Exception(call.MethodName)).GetTransparentProxy();
    var cm=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ConfigurationManager",true),call=>call.MethodName=="get_ActiveConfiguration"?config:throw new Exception(call.MethodName)).GetTransparentProxy();
    var document=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>{
     switch(call.MethodName){case "GetPathName":return rootPath;case "GetType":return 2;case "GetTitle":return "ROOT.SLDASM";case "IsOpenedViewOnly":return false;case "get_ConfigurationManager":return cm;case "get_FeatureManager":return fm;default:throw new Exception(call.MethodName);}
    }).GetTransparentProxy();
    var scan=Type("SolidWorksReferenceTreeScanner").GetMethod("ScanDocument",Flags);scanner=New("SolidWorksReferenceTreeScanner",app);
    try
    {
     scanned=scan.Invoke(scanner,new object[]{document,true});
     if(mode=="true-cycle")throw new Exception("True native cycle was accepted");
     direct=((IEnumerable)Get(scanned,"Children")).Cast<object>().ToArray();
     var expected=mode=="visual-order"?new[]{"SUB-2","SUB-1"}:new[]{"SUB-1","SUB-2"};
     if(!direct.Select(node=>(string)Get(node,"ComponentSelectionName")).SequenceEqual(expected)||direct.Any(node=>(string)Get(node,"FullPath")!=subPath))throw new Exception("Native membership, instance or visual order lost: "+mode);
     if(mode=="different-configuration"&&((IList)Get(direct[0],"Children")).Count!=1)throw new Exception("Different configuration was rejected as a cycle");
    }
    catch(TargetInvocationException error)when(mode=="true-cycle"&&error.InnerException is InvalidOperationException&&error.InnerException.Message.Contains("真实组件引用形成循环"))
    {
     scanned=scan.Invoke(scanner,new object[]{document,false});var child=((IList)Get(scanned,"Children"))[0];var cycle=((IList)Get(child,"Children"))[0];
     if(string.IsNullOrWhiteSpace((string)Get(cycle,"ArchiveReadError"))||((IList)Get(cycle,"Children")).Count!=0)throw new Exception("Non-strict scan failed to stop and mark true cycle");
    }
    Console.WriteLine("PASS: authoritative component membership "+mode);
   }
  }
  finally{Directory.Delete(folder,true);}
 }
 static void StrictScanMatrix()
 {
  var folder=Path.Combine(Path.GetTempPath(),"pdm-strict-scan-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  try
  {
   var assemblyPath=Path.Combine(folder,"ROOT.SLDASM");var partPath=Path.Combine(folder,"PART.SLDPRT");var subPath=Path.Combine(folder,"SUB.SLDASM");
   File.WriteAllText(assemblyPath,"root fixture");File.WriteAllText(partPath,"part fixture");File.WriteAllText(subPath,"sub fixture");
   var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var interop=appType.Assembly;
   var componentType=interop.GetType("SolidWorks.Interop.sldworks.Component2",true);
   var constants=Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(assembly.Location),"SolidWorks.Interop.swconst.dll"));
   var suppressionType=constants.GetType("SolidWorks.Interop.swconst.swComponentSuppressionState_e",true);
   Func<string,int> state=name=>Convert.ToInt32(Enum.Parse(suppressionType,name));
   foreach(var mode in new[]{"resolved","fully-resolved","lightweight","fully-lightweight","suppressed","hidden","virtual","speedpak","state-error","invalid-state"})
   {
    var component=new Proxy(componentType,call=>{
     switch(call.MethodName)
     {
      case "get_IsVirtual":return mode=="virtual";
      case "get_IsSpeedPak":return mode=="speedpak";
      case "GetSuppression2":
       if(mode=="state-error")throw new COMException("simulated state read failure");
       return mode=="invalid-state"?99:state(mode=="resolved"?"swComponentResolved":mode=="lightweight"?"swComponentLightweight":mode=="fully-lightweight"?"swComponentFullyLightweight":mode=="suppressed"?"swComponentSuppressed":"swComponentFullyResolved");
      case "IsHidden":return mode=="hidden";
      default:throw new Exception("Unexpected state mutation "+call.MethodName);
     }
    }).GetTransparentProxy();
    object result=null;var rejected=false;
    try{result=Type("SolidWorksReferenceTreeScanner").GetMethod("GetStatus",Flags).Invoke(null,new object[]{component,partPath,true});}
    catch(TargetInvocationException error)when(error.InnerException is InvalidOperationException){rejected=true;}
    var blocked=mode=="state-error"||mode=="invalid-state";
    var expected=mode=="virtual"?"Virtual":mode=="hidden"?"Hidden":mode=="suppressed"?"Suppressed":mode.Contains("lightweight")?"Lightweight":"Normal";
    if(rejected!=blocked||!blocked&&result.ToString()!=expected)throw new Exception("Incorrect strict component state: "+mode);
    Console.WriteLine("PASS: strict component state "+mode+(rejected?" rejected":" retained as "+expected));
   }
   foreach(var mode in new[]{"multi-configuration","mixed-states","leaf-null","root-null","children-error","non-array","invalid-array-item","nested-assembly-null","model-state-error","view-only"})
   {
    object[] parts=null;
    Func<bool,int,object> component=(isRoot,index)=>new Proxy(componentType,call=>{
     switch(call.MethodName)
     {
      case "GetPathName":return isRoot?assemblyPath:mode=="nested-assembly-null"&&index==1?subPath:partPath;
      case "get_Name2":return isRoot?"ROOT":"PART-"+index;
      case "get_ReferencedConfiguration":return isRoot?"":index==0?"CONFIG-A":"CONFIG-B";
      case "get_IsVirtual":return !isRoot&&mode=="mixed-states"&&index==5;
      case "get_IsSpeedPak":return false;
      case "IsHidden":return !isRoot&&mode=="mixed-states"&&index==4;
      case "GetSuppression2":return state(!isRoot&&mode=="mixed-states"?(index==1?"swComponentLightweight":index==2?"swComponentFullyLightweight":index==3?"swComponentSuppressed":"swComponentFullyResolved"):"swComponentFullyResolved");
      case "GetModelDoc2":if(mode=="model-state-error")throw new COMException("simulated model state failure");return null;
      case "GetChildren":
       if(!isRoot)return mode=="leaf-null"||mode=="nested-assembly-null"&&index==1?null:new object[0];
       if(mode=="children-error")throw new COMException("simulated child enumeration failure");
       if(mode=="root-null")return null;
       if(mode=="non-array")return "invalid native result";
       if(mode=="invalid-array-item")return new object[]{parts[0],"invalid component"};
       return parts;
      default:throw new Exception("Unexpected component mutation "+call.MethodName);
     }
    }).GetTransparentProxy();
    parts=Enumerable.Range(0,mode=="mixed-states"?6:2).Select(index=>component(false,index)).ToArray();var rootComponent=component(true,0);
    var configuration=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Configuration",true),call=>call.MethodName=="get_Name"?"ROOT-CONFIG":call.MethodName=="GetRootComponent3"?rootComponent:throw new Exception("Configuration changed: "+call.MethodName)).GetTransparentProxy();
    var manager=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ConfigurationManager",true),call=>call.MethodName=="get_ActiveConfiguration"?configuration:throw new Exception(call.MethodName)).GetTransparentProxy();
    var model=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>{
     switch(call.MethodName){case "GetPathName":return assemblyPath;case "GetType":return 2;case "GetTitle":return "ROOT.SLDASM";case "IsOpenedViewOnly":return mode=="view-only";case "get_ConfigurationManager":return manager;case "get_FeatureManager":return null;default:throw new Exception("Unexpected model mutation "+call.MethodName);}
    }).GetTransparentProxy();
    var app=new Proxy(appType,call=>call.MethodName=="GetType"?appType:call.MethodName=="get_Visible"?true:throw new Exception("Unexpected application mutation "+call.MethodName)).GetTransparentProxy();
    var scanner=New("SolidWorksReferenceTreeScanner",app);var rejected=false;object result=null;
    try{result=Type("SolidWorksReferenceTreeScanner").GetMethod("ScanDocument",Flags).Invoke(scanner,new object[]{model,true});}
    catch(TargetInvocationException error)when(error.InnerException is InvalidOperationException){rejected=true;}
    var blocked=mode!="multi-configuration"&&mode!="mixed-states"&&mode!="leaf-null"&&mode!="view-only";
    if(rejected!=blocked)throw new Exception("Incorrect strict structure gate: "+mode+" rejected="+rejected);
    if(!blocked)
    {
     var children=((IEnumerable)Get(result,"Children")).Cast<object>().ToArray();
     if(children.Length!=parts.Length||(string)Get(result,"Configuration")!="ROOT-CONFIG"||(string)Get(children[0],"Configuration")!="CONFIG-A"||(string)Get(children[1],"Configuration")!="CONFIG-B")throw new Exception("Repeated configuration instances were omitted or switched");
     if(mode=="mixed-states"&&!children.Select(child=>Get(child,"Status").ToString()).SequenceEqual(new[]{"Normal","Lightweight","Lightweight","Suppressed","Hidden","Virtual"}))throw new Exception("Hidden/suppressed/lightweight/virtual components were dropped or relabeled");
    }
    if(File.ReadAllText(assemblyPath)!="root fixture"||File.ReadAllText(partPath)!="part fixture"||File.ReadAllText(subPath)!="sub fixture")throw new Exception("Scan changed model bytes");
    Console.WriteLine("PASS: strict structure "+mode+(rejected?" safely rejected":" complete without save/configuration switch"));
    if(mode=="children-error"||mode=="model-state-error")
    {
     var display=Type("SolidWorksReferenceTreeScanner").GetMethod("ScanDocument",Flags).Invoke(scanner,new object[]{model,false});
     if(string.IsNullOrWhiteSpace((string)Get(display,"ArchiveReadError")))throw new Exception("Display scan hid incomplete native data: "+mode);
     var archiveRejected=false;
     try{Type("PdmApiClient").GetMethod("ValidateArchiveReferenceCompleteness",Flags).Invoke(null,new[]{display});}
     catch(TargetInvocationException error)when(error.InnerException is InvalidOperationException){archiveRejected=true;}
     if(!archiveRejected)throw new Exception("Display-only fallback was accepted for archive: "+mode);
     Console.WriteLine("PASS: display fallback retains "+mode+" diagnostic and archive refuses it");
    }
   }
  }
  finally{Directory.Delete(folder,true);}
 }
 static void SixDrawingDiscoveryScenario()
 {
  NativeDesignDependencyScenario();
  LegacyDesignReferenceScenario();
  HistoricalOwnerScenario();
  BusyControlledOpenScenario();
  ControlledParameterIntegrityScenario();
  var folder=Path.Combine(Path.GetTempPath(),"pdm-six-drawings-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  try
  {
   var modelPath=Path.Combine(folder,"MODEL.SLDPRT");File.WriteAllText(modelPath,"model fixture");
   var drawings=Enumerable.Range(1,6).Select(index=>Path.Combine(folder,"independent-"+index+".SLDDRW")).ToArray();
   foreach(var drawing in drawings)File.WriteAllText(drawing,"drawing fixture");
   var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var interop=appType.Assembly;
   foreach(var mode in new[]{"all-six","sixth-read-error","sixth-null","sixth-invalid"})
   {
    var root=New("CadTreeNode");Set(root,"FullPath",modelPath);Set(root,"FileName","MODEL.SLDPRT");Set(root,"Kind",Enum.Parse(Type("CadDocumentKind"),"Part"));
    // The failing sixth drawing is already associated in the current design tree.
    // Unrelated candidates are covered separately and must not block this batch.
    if(mode!="all-six"){var known=New("CadTreeNode");Set(known,"Kind",Enum.Parse(Type("CadDocumentKind"),"Drawing"));Set(known,"FullPath",drawings[5]);((IList)Get(root,"Children")).Add(known);}
    var cwd="original-cwd";var readPaths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);object activeNative=null;
    var app=new Proxy(appType,call=>{
     if(call.MethodName=="GetType")return appType;
     if(call.MethodName=="get_ActiveDoc"||call.MethodName=="ActivateDoc3")return activeNative;
     if(call.MethodName=="GetOpenDocumentByName")return (string)call.Args[0]==modelPath?activeNative:null;
     if(call.MethodName=="GetCurrentWorkingDirectory")return cwd;
     if(call.MethodName=="SetCurrentWorkingDirectory"){cwd=(string)call.Args[0];return true;}
     if(call.MethodName=="GetDocumentDependencies2")
     {
      var drawing=(string)call.Args[0];readPaths.Add(drawing);cwd="native-search-cwd";
      if(drawing==drawings[5]){if(mode=="sixth-read-error")throw new COMException("simulated last drawing read failure");if(mode=="sixth-null")return null;if(mode=="sixth-invalid")return new object[]{"unpaired reference"};}
      return new object[]{"MODEL",modelPath};
     }
     throw new Exception("Unexpected application mutation "+call.MethodName);
    }).GetTransparentProxy();
    var pack=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.PackAndGo",true),call=>{
     if(call.MethodName=="GetType")return interop.GetType("SolidWorks.Interop.sldworks.PackAndGo",true);
     if(call.MethodName=="set_IncludeDrawings"||call.MethodName=="set_IncludeSuppressed")return null;
     if(call.MethodName=="GetDocumentNames"){var output=(object[])call.Args.Clone();output[0]=new[]{modelPath}.Concat(drawings).ToArray();return new ReturnMessage(true,output,output.Length,call.LogicalCallContext,call);}
     throw new Exception("Unexpected PackAndGo mutation "+call.MethodName);
    }).GetTransparentProxy();
    var extension=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true),call=>call.MethodName=="GetType"?interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true):call.MethodName=="GetPackAndGo"?pack:call.MethodName=="ListExternalFileReferences2"?null:throw new Exception(call.MethodName)).GetTransparentProxy();
    var model=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetType"?1:call.MethodName=="get_Extension"?extension:call.MethodName=="GetPathName"?modelPath:call.MethodName=="GetTitle"?Path.GetFileName(modelPath):call.MethodName=="GetEquationMgr"||call.MethodName=="GetDesignTable"?null:throw new Exception(call.MethodName)).GetTransparentProxy();
    activeNative=model;
    var scanner=New("SolidWorksReferenceTreeScanner",app);var rejected=false;
    try{Type("SolidWorksReferenceTreeScanner").GetMethod("AddNativeAssociatedDrawings",Flags).Invoke(scanner,new[]{model,root});}
    catch(TargetInvocationException error)when(error.InnerException is InvalidOperationException){rejected=true;}
    if(rejected||readPaths.Count!=6||cwd!="original-cwd")throw new Exception("Drawing index failure blocked native file collection or changed search directory: "+mode);
    var included=((IEnumerable)Get(root,"Children")).Cast<object>().Select(node=>(string)Get(node,"FullPath")).ToArray();
    if(!rejected&&(included.Length!=6||drawings.Except(included,StringComparer.OrdinalIgnoreCase).Any()))throw new Exception("One of six associated drawings was silently omitted");
    if(drawings.Any(path=>File.ReadAllText(path)!="drawing fixture"))throw new Exception("Drawing discovery changed source bytes");
    Console.WriteLine("PASS: six associated drawings "+mode+" all preserved; incomplete index does not block native files");
   }
  }
  finally{Directory.Delete(folder,true);}
 }
 static void NativeDesignDependencyScenario()
 {
  var interop=Type("PdmAddin").GetField("application",Flags).FieldType.Assembly;
  foreach(var linked in new[]{false,true})
  {
   var sources=new[]{@"C:\source\broken.SLDPRT",@"C:\source\locked.SLDPRT",@"C:\source\active.SLDPRT",@"C:\source\out-of-context.SLDPRT",@"C:\source\dangling.STEP"};
   var extension=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true),call=>{
    if(call.MethodName!="ListExternalFileReferences2")throw new Exception(call.MethodName);
    var output=(object[])call.Args.Clone();output[0]=sources;output[4]=new[]{0,1,3,4,5};
    return new ReturnMessage(null,output,output.Length,call.LogicalCallContext,call);
   }).GetTransparentProxy();
   var equations=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.EquationMgr",true),call=>
    call.MethodName=="get_LinkToFile"?linked:call.MethodName=="get_FilePath"?@"C:\source\参数.txt":throw new Exception(call.MethodName)).GetTransparentProxy();
   var model=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>
    call.MethodName=="GetType"?1:call.MethodName=="get_Extension"?extension:call.MethodName=="GetEquationMgr"?equations:call.MethodName=="GetDesignTable"?null:throw new Exception(call.MethodName)).GetTransparentProxy();
   var actual=((IEnumerable)Type("NativeDesignDependencies").GetMethod("Read",Flags).Invoke(null,new[]{model})).Cast<string>().ToArray();
   if(sources.Take(2).Intersect(actual).Any()||sources.Skip(2).Except(actual).Any()
      ||actual.Contains(@"C:\source\参数.txt")!=linked)throw new Exception("有效设计源、断链历史或方程链接分类错误");
   Console.WriteLine("PASS: active design sources retained; locked and broken history excluded; equation linked="+linked);
  }
  foreach(var states in new[]{new[]{1,1},new[]{1,3},new[]{1,4},new[]{1,5},new[]{1},null})
  {
   var source=@"C:\source\shared.SLDPRT";
   var extension=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true),call=>{
    if(call.MethodName!="ListExternalFileReferences2")throw new Exception(call.MethodName);
    var output=(object[])call.Args.Clone();output[0]=new[]{source,source};output[4]=states;
    return new ReturnMessage(null,output,output.Length,call.LogicalCallContext,call);
   }).GetTransparentProxy();
   var model=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>
    call.MethodName=="GetType"?1:call.MethodName=="get_Extension"?extension:call.MethodName=="GetPathName"?@"C:\controlled\OWNER.SLDPRT":call.MethodName=="GetEquationMgr"||call.MethodName=="GetDesignTable"?null:throw new Exception(call.MethodName)).GetTransparentProxy();
   var actual=((IEnumerable)Type("NativeDesignDependencies").GetMethod("Read",Flags).Invoke(null,new[]{model})).Cast<string>().ToArray();
   var required=states==null||states.Length!=2||states[1]!=1;
   if(actual.Contains(source)!=required)throw new Exception("Active or unknown reference was hidden by another locked reference");
   Type("NativeDesignDependencies").GetMethod("Validate",Flags).Invoke(null,new object[]{model,new Dictionary<string,string>()});
   Exception failure=null;
   try{Type("NativeDesignDependencies").GetMethod("Validate",Flags).Invoke(null,new object[]{model,new Dictionary<string,string>{{"shared.SLDPRT",@"C:\controlled\shared.SLDPRT"}}});}
   catch(TargetInvocationException error){failure=error.InnerException;}
   if(failure!=null)throw new Exception("Saved feature addresses are diagnostic only; actual loaded paths are checked separately",failure);
   if(failure!=null)
   {
    var message=(string)Type("PdmAddin").GetMethod("OpenDocumentErrorMessage",Flags).Invoke(null,new object[]{failure});
    if(!message.Contains("OWNER.SLDPRT")||!message.Contains("shared.SLDPRT")||message.Contains("被占用"))throw new Exception("Design-reference failure was reported as a file-lock error");
   }
   Console.WriteLine("PASS: outside-package history does not block; packaged source status="+(states==null?"unknown":string.Join(",",states))+" validated="+required);
  }
 }
 static void ControlledParameterIntegrityScenario()
 {
  var folder=Path.Combine(Path.GetTempPath(),"pdm-parameter-integrity-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  try
  {
   var root=Path.Combine(folder,"ROOT.SLDASM");var source=Path.Combine(folder,"参数.txt");
   File.WriteAllText(root,"unchanged native");File.WriteAllText(source,"changed parameters");
   var manifest=New("ControlledOpenManifestDto");var files=(IList)Activator.CreateInstance(Property(manifest,"Files").PropertyType);
   foreach(var path in new[]{root,source})
   {
    var file=New("ControlledOpenFileDto");Set(file,"FileName",Path.GetFileName(path));Set(file,"RelativePath",Path.GetFileName(path));
    Set(file,"Sha256",path==source?new string('F',64):(string)Type("PdmAddin").GetMethod("ComputeFileHash",Flags).Invoke(null,new object[]{path}));
    files.Add(file);
   }
   Set(manifest,"Files",files);
   var appType=Type("PdmAddin").GetField("application",Flags).FieldType;
   var app=new Proxy(appType,call=>call.MethodName=="GetDocuments"?null:throw new Exception("Native access before dependency integrity check: "+call.MethodName)).GetTransparentProxy();
   var rejected=false;
   try{Type("ControlledReferenceMaterializer").GetMethod("Prepare",Flags).Invoke(null,new[]{app,(object)root,manifest});}
   catch(TargetInvocationException error)when(error.InnerException is IOException){rejected=true;}
   if(!rejected||File.ReadAllText(root)!="unchanged native"||File.ReadAllText(source)!="changed parameters")throw new Exception("Changed parameter source was used or overwritten");
   Console.WriteLine("PASS: changed parameter source blocks before any native rewrite; all files preserved");
  }
  finally{Directory.Delete(folder,true);}
 }
 static void NativeManifestScenario()
 {
  var directory=Path.Combine(Path.GetTempPath(),"pdm-native-manifest-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
  var virtualTop=Path.Combine(Path.GetTempPath(),"swx"+Guid.NewGuid().ToString("N"));
  try
  {
   var rootPath=Path.Combine(directory,"ROOT.SLDASM");var partPath=Path.Combine(directory,"PART.SLDPRT");var drawingPath=Path.Combine(directory,"DRAWING.SLDDRW");
   foreach(var path in new[]{rootPath,partPath,drawingPath})File.WriteAllText(path,System.IO.Path.GetFileName(path));
   var root=New("CadTreeNode");Set(root,"FullPath",rootPath);Set(root,"Kind",Enum.Parse(Type("CadDocumentKind"),"Assembly"));
   var part=New("CadTreeNode");Set(part,"FullPath",partPath);Set(part,"Kind",Enum.Parse(Type("CadDocumentKind"),"Part"));
   var drawing=New("CadTreeNode");Set(drawing,"FullPath",drawingPath);Set(drawing,"Kind",Enum.Parse(Type("CadDocumentKind"),"Drawing"));
   ((IList)Get(root,"Children")).Add(part);((IList)Get(root,"Children")).Add(drawing);
   var oldPath=Path.Combine(directory,"old","PART.SLDPRT");Set(part,"SourceReferencePath",oldPath);
   var sameNamePath=Path.Combine(directory,"other","PART.SLDPRT");Directory.CreateDirectory(Path.GetDirectoryName(sameNamePath));File.WriteAllText(sameNamePath,"different content");
   var extraPath=Path.Combine(directory,"UNSEEN.SLDPRT");File.WriteAllText(extraPath,"extra model");
   var secondExtraPath=Path.Combine(directory,"六角螺母C级-M6.SLDPRT");File.WriteAllText(secondExtraPath,"second native dependency");
   var externalPath=Path.Combine(directory,"TABLE.xlsx");File.WriteAllText(externalPath,"external dependency");
   var validate=Type("NativeArchiveManifest").GetMethod("Validate",Flags);
   foreach(var mode in new[]{"all-in-tree","verified-old-path","unseen-model","same-name-other-path","changed-old-path","missing-file","external-file"})
   {
    if(mode=="changed-old-path"){Directory.CreateDirectory(Path.GetDirectoryName(oldPath));File.WriteAllText(oldPath,"different from verified part");}
    var input=mode=="all-in-tree"?new[]{rootPath,partPath,drawingPath}:mode=="verified-old-path"?new[]{rootPath,oldPath,drawingPath}:
     mode=="unseen-model"?new[]{rootPath,partPath,drawingPath,extraPath,secondExtraPath}:mode=="same-name-other-path"?new[]{rootPath,sameNamePath,drawingPath}:
     mode=="changed-old-path"?new[]{rootPath,oldPath,drawingPath}:mode=="missing-file"?new[]{rootPath,partPath,drawingPath,Path.Combine(directory,"MISSING.SLDPRT")}:
     new[]{rootPath,partPath,drawingPath,externalPath};
    var rejected=false;IReadOnlyList<string> external=null;try{external=(IReadOnlyList<string>)validate.Invoke(null,new object[]{root,input});}catch(TargetInvocationException error)when(error.InnerException is InvalidOperationException){rejected=true;}
    if(rejected)throw new Exception("Tree scope was blocked by an outside file while actual tree files were intact: "+mode);
    if(!rejected&&((IList)Get(root,"Children")).Count!=2)throw new Exception("Outside file added to real structure: "+mode);
    if(mode=="unseen-model"&&(external.Count!=2||!external.Contains(extraPath)||!external.Contains(secondExtraPath)))throw new Exception("Outside references not reported");    Console.WriteLine("PASS: native manifest "+mode);
   }
   var embeddedFolder=Path.Combine(virtualTop,"VC~~","STEP-assembly");Directory.CreateDirectory(embeddedFolder);
   var embeddedAssemblyPath=Path.Combine(embeddedFolder,"STEP-virtual^ROOT.SLDASM");
   var embeddedPartPath=Path.Combine(embeddedFolder,"STEP-part^ROOT.SLDPRT");
   var embeddedChildPath=Path.Combine(embeddedFolder,"STEP-rod^ROOT.SLDPRT");
   File.WriteAllText(embeddedAssemblyPath,"temporary embedded assembly");File.WriteAllText(embeddedPartPath,"temporary embedded part");
   var embeddedAssembly=New("CadTreeNode");Set(embeddedAssembly,"FullPath",embeddedAssemblyPath);Set(embeddedAssembly,"FileName",Path.GetFileName(embeddedAssemblyPath));
   Set(embeddedAssembly,"Kind",Enum.Parse(Type("CadDocumentKind"),"Assembly"));Set(embeddedAssembly,"Status",Enum.Parse(Type("CadReferenceStatus"),"Virtual"));
   var obsoleteIdentity=Guid.NewGuid();Set(embeddedAssembly,"DocumentId",obsoleteIdentity);Set(embeddedAssembly,"Revision","W1");
   var embeddedPart=New("CadTreeNode");Set(embeddedPart,"FullPath",embeddedPartPath);Set(embeddedPart,"Kind",Enum.Parse(Type("CadDocumentKind"),"Part"));
   Set(embeddedPart,"Status",Enum.Parse(Type("CadReferenceStatus"),"Virtual"));
   var embeddedChild=New("CadTreeNode");Set(embeddedChild,"FullPath",embeddedChildPath);Set(embeddedChild,"Kind",Enum.Parse(Type("CadDocumentKind"),"Part"));
   Set(embeddedChild,"Status",Enum.Parse(Type("CadReferenceStatus"),"Normal"));
   ((IList)Get(embeddedAssembly,"Children")).Add(embeddedPart);((IList)Get(embeddedAssembly,"Children")).Add(embeddedChild);
   ((IList)Get(root,"Children")).Add(embeddedAssembly);
   var modelItems=(IEnumerable)Type("PdmAddin").GetMethod("BuildBatchOperationItems",Flags).Invoke(null,new[]{root});
   if(modelItems.Cast<object>().Any(item=>new[]{embeddedAssemblyPath,embeddedPartPath,embeddedChildPath}.Contains((string)Get(Get(item,"Node"),"FullPath"))))
    throw new Exception("SolidWorks temporary virtual components became standalone archive files");
   var embeddedFiles=new[]{rootPath,partPath,drawingPath,embeddedAssemblyPath,embeddedPartPath,embeddedChildPath};
   var virtualExternal=(IReadOnlyList<string>)validate.Invoke(null,new object[]{root,embeddedFiles});
   if(virtualExternal.Count!=0)throw new Exception("Verified virtual components were treated as external data");
   Set(embeddedChild,"Status",Enum.Parse(Type("CadReferenceStatus"),"Virtual"));
   var snapshotRoot=New("CadTreeNode");Set(snapshotRoot,"FullPath",rootPath);Set(snapshotRoot,"FileName",Path.GetFileName(rootPath));
   Set(snapshotRoot,"Kind",Enum.Parse(Type("CadDocumentKind"),"Assembly"));Set(snapshotRoot,"DocumentId",Guid.NewGuid());
   ((IList)Get(snapshotRoot,"Children")).Add(embeddedAssembly);
   var request=Type("PdmApiClient").GetMethod("ToRequestNode",Flags).Invoke(null,new object[]{snapshotRoot,true,null});
   if(new JavaScriptSerializer().Serialize(request).Contains(obsoleteIdentity.ToString()))throw new Exception("Virtual component's stale PDM identity was persisted");
   Console.WriteLine("PASS: STEP-imported embedded virtual assembly and parts stay inside parent; no temporary file or stale identity archived");
   var priorSessionPart=Path.Combine(Path.GetTempPath(),"swx"+Guid.NewGuid().ToString("N"),"VC~~","STEP-assembly",Path.GetFileName(embeddedPartPath));
   var priorSessionFiles=new[]{rootPath,partPath,drawingPath,embeddedAssemblyPath,priorSessionPart,embeddedChildPath};
   if(((IReadOnlyList<string>)validate.Invoke(null,new object[]{root,priorSessionFiles})).Count!=0)
    throw new Exception("Prior SolidWorks session's virtual path was treated as an external file");
   Console.WriteLine("PASS: stale swx directory reconciles only by complete verified embedded hierarchy");
   var foreignSessionPart=Path.Combine(Path.GetPathRoot(Path.GetTempPath()),"Users","archived-other-user","AppData","Local","Temp","swx12345","VC~~","STEP-assembly",Path.GetFileName(embeddedPartPath));
   var foreignSessionFiles=new[]{rootPath,partPath,drawingPath,embeddedAssemblyPath,foreignSessionPart,embeddedChildPath};
   if(((IReadOnlyList<string>)validate.Invoke(null,new object[]{root,foreignSessionFiles})).Count!=0)
    throw new Exception("Another Windows user's saved virtual path was treated as an external file");
   Console.WriteLine("PASS: foreign-user Temp/swx virtual paths require the same complete verified embedded hierarchy");
   var unknownPath=Path.Combine(embeddedFolder,"UNVERIFIED^ROOT.SLDPRT");File.WriteAllText(unknownPath,"unknown temporary file");
   var rejectedUnknown=false;try{validate.Invoke(null,new object[]{root,embeddedFiles.Concat(new[]{unknownPath}).ToArray()});}
   catch(TargetInvocationException error)when(error.InnerException is InvalidOperationException){rejectedUnknown=true;}
   if(rejectedUnknown)throw new Exception("Outside temporary file blocked tree-only archive");
   Console.WriteLine("PASS: temporary CAD outside real tree is reported without entering the archive");
   var otherVirtualTop=Path.Combine(Path.GetTempPath(),"swx"+Guid.NewGuid().ToString("N"));
   var ambiguousPath=Path.Combine(otherVirtualTop,"VC~~","STEP-assembly",Path.GetFileName(embeddedPartPath));
   var ambiguous=New("CadTreeNode");Set(ambiguous,"FullPath",ambiguousPath);Set(ambiguous,"Kind",Enum.Parse(Type("CadDocumentKind"),"Part"));
   Set(ambiguous,"Status",Enum.Parse(Type("CadReferenceStatus"),"Virtual"));((IList)Get(root,"Children")).Add(ambiguous);
   var rejectedAmbiguous=false;try{validate.Invoke(null,new object[]{root,priorSessionFiles});}
   catch(TargetInvocationException error)when(error.InnerException is InvalidOperationException){rejectedAmbiguous=true;}
   if(rejectedAmbiguous||!(bool)Get(root,"StructureIndexPending")||(string)Get(ambiguous,"FullPath")!=ambiguousPath)throw new Exception("Ambiguous embedded history must retain native parent and report pending index without rebinding");
   Console.WriteLine("PASS: ambiguous historical virtual address preserves embedded parent and marks index pending without rebinding");
   if(File.ReadAllText(partPath)!="PART.SLDPRT")throw new Exception("Native manifest modified a source CAD file");
  }
  finally{Directory.Delete(directory,true);if(Directory.Exists(virtualTop))Directory.Delete(virtualTop,true);}
 }
 static void PlannedTaskTimerScenario(Form host)
 {
  using(var pane=(Control)New("PdmTaskPaneControl",string.Empty))
  {
   pane.Dock=DockStyle.Fill;host.Controls.Add(pane);pane.CreateControl();
   var requests=0;Type("PdmTaskPaneControl").GetEvent("PlannedTasksRefreshRequested").AddEventHandler(pane,new EventHandler((_,__)=>requests++));
   Type("PdmTaskPaneControl").GetMethod("SetAuthenticatedUser").Invoke(pane,new object[]{"验收用户","fixture"});
   Type("PdmTaskPaneControl").GetMethod("SetPlannedTasks").Invoke(pane,new object[]{new[]{"任务一","任务二"}});
   var scroll=(System.Windows.Forms.Timer)Field(pane,"plannedTaskTimer");var refresh=(System.Windows.Forms.Timer)Field(pane,"plannedTaskRefreshTimer");
   var tick=typeof(System.Windows.Forms.Timer).GetMethod("OnTick",Flags);
   if(!scroll.Enabled||!refresh.Enabled||refresh.Interval<300000)throw new Exception("Planned task refresh interval is not independent/bounded");
   for(var index=0;index<100;index++)tick.Invoke(scroll,new object[]{EventArgs.Empty});
   if(requests!=0)throw new Exception("Visual task scrolling requested network refresh");
   tick.Invoke(refresh,new object[]{EventArgs.Empty});if(requests!=1)throw new Exception("Independent refresh timer did not request exactly one update");
   Type("PdmTaskPaneControl").GetMethod("SetAuthenticatedUser").Invoke(pane,new object[]{"",""});
   if(scroll.Enabled||refresh.Enabled)throw new Exception("Logged-out task timers still active");
   host.Controls.Remove(pane);
   Console.WriteLine("PASS: 100 planned-task scroll ticks cause zero network events; independent five-minute refresh and logout stop verified");
  }
 }
 static void DrawingDiscoveryScenario()
 {
  var folder=Path.Combine(Path.GetTempPath(),"pdm-drawings-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  var identity=Type("PdmDocumentIdentityStore");var rootField=identity.GetField("workspaceRootResolver",Flags);var bindings=identity.GetField("bindingDirectory",Flags);
  var oldRoot=rootField.GetValue(null);var oldBindings=bindings.GetValue(null);
  rootField.SetValue(null,new Func<string>(()=>folder));bindings.SetValue(null,Path.Combine(folder,"bindings"));
  try
  {
   foreach(var mode in new[]{"variant-array","searched-path","bound-original","foreign-project","read-error","missing-drawing"})
   {
    var area=Path.Combine(folder,mode);Directory.CreateDirectory(area);var current=Path.Combine(area,"PART.SLDPRT");var original=Path.Combine(area,"old","PART.SLDPRT");Directory.CreateDirectory(Path.GetDirectoryName(original));
    var drawing=Path.Combine(area,"independent-name.SLDDRW");File.WriteAllText(current,"model");File.WriteAllText(original,"model");if(mode!="missing-drawing")File.WriteAllText(drawing,"drawing");
    var project=Guid.NewGuid();var id=Guid.NewGuid();
    identity.GetMethod("TryWriteControlledVersion",Flags).Invoke(null,new object[]{current,id,project,Guid.NewGuid(),"W1","hash",5L});
    identity.GetMethod("TryWriteControlledVersion",Flags).Invoke(null,new object[]{original,id,mode=="foreign-project"?Guid.NewGuid():project,Guid.NewGuid(),"W1","hash",5L});
    var root=New("CadTreeNode");Set(root,"FullPath",Path.Combine(area,"ROOT.SLDASM"));Set(root,"FileName","ROOT.SLDASM");
    var part=New("CadTreeNode");Set(part,"FullPath",current);Set(part,"FileName","PART.SLDPRT");Set(part,"Kind",Enum.ToObject(Type("CadDocumentKind"),1));Set(part,"DocumentId",id);Set(part,"Configuration","默认");((IList)Get(root,"Children")).Add(part);
    var repeated=New("CadTreeNode");Set(repeated,"FullPath",current);Set(repeated,"FileName","PART.SLDPRT");Set(repeated,"Kind",Enum.ToObject(Type("CadDocumentKind"),1));Set(repeated,"Configuration","另一配置");((IList)Get(root,"Children")).Add(repeated);
    if(mode=="missing-drawing"||mode=="read-error"){var expected=New("CadTreeNode");Set(expected,"Kind",Enum.Parse(Type("CadDocumentKind"),"Drawing"));Set(expected,"FullPath",drawing);((IList)Get(part,"Children")).Add(expected);}
    var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var interop=appType.Assembly;var cwd="original-working-directory";var include=false;var suppressed=false;var dependenciesRead=0;object activeNative=null;
    var app=new Proxy(appType,call=>{
     if(call.MethodName=="GetType")return appType;
     if(call.MethodName=="get_ActiveDoc"||call.MethodName=="ActivateDoc3")return activeNative;
     if(call.MethodName=="GetOpenDocumentByName")return (string)call.Args[0]==current?activeNative:null;
     if(call.MethodName=="GetCurrentWorkingDirectory")return cwd;
     if(call.MethodName=="SetCurrentWorkingDirectory"){cwd=(string)call.Args[0];return true;}
     if(call.MethodName=="GetDocumentDependencies2"){
      dependenciesRead++; if(mode=="read-error")throw new IOException("simulated native read failure");
      cwd="changed-by-native-search";
      var path=mode=="variant-array"||mode=="searched-path"&&(bool)call.Args[2]?current:original;
      return new object[]{"",path};
     }
     throw new Exception("Unexpected native write "+call.MethodName);
    }).GetTransparentProxy();
    var pack=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.PackAndGo",true),call=>{
     if(call.MethodName=="GetType")return interop.GetType("SolidWorks.Interop.sldworks.PackAndGo",true);
     if(call.MethodName=="set_IncludeDrawings"){include=(bool)call.Args[0];return null;}
     if(call.MethodName=="set_IncludeSuppressed"){suppressed=(bool)call.Args[0];return null;}
     if(call.MethodName=="GetDocumentNames"){var output=(object[])call.Args.Clone();output[0]=new object[]{current,drawing};return new ReturnMessage(true,output,output.Length,call.LogicalCallContext,call);}
     throw new Exception("Unexpected PackAndGo write "+call.MethodName);
    }).GetTransparentProxy();
    var extension=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true),call=>call.MethodName=="GetType"?interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true):call.MethodName=="GetPackAndGo"?pack:call.MethodName=="ListExternalFileReferences2"?null:throw new Exception(call.MethodName)).GetTransparentProxy();
    var model=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetType"?1:call.MethodName=="get_Extension"?extension:call.MethodName=="GetPathName"?current:call.MethodName=="GetTitle"?Path.GetFileName(current):call.MethodName=="GetEquationMgr"||call.MethodName=="GetDesignTable"?null:throw new Exception(call.MethodName)).GetTransparentProxy();
    activeNative=model;
    var scanner=New("SolidWorksReferenceTreeScanner",app);var failed=false;
    try{Type("SolidWorksReferenceTreeScanner").GetMethod("AddNativeAssociatedDrawings",Flags).Invoke(scanner,new[]{model,root});}
    catch(TargetInvocationException e)when(e.InnerException is InvalidOperationException){failed=true;}
    if(failed!=(mode=="missing-drawing"))throw new Exception("Incorrect drawing discovery gate "+mode);
    if(!include||!suppressed||cwd!="original-working-directory")throw new Exception("Native drawing scan mutated user settings "+mode);
    if(!failed && mode!="foreign-project" && mode!="read-error" && (((IList)Get(part,"Children")).Count!=1||((IList)Get(repeated,"Children")).Count!=1))throw new Exception("Drawing missing from repeated/configuration instances "+mode+" counts="+((IList)Get(part,"Children")).Count+"/"+((IList)Get(repeated,"Children")).Count+" deps="+dependenciesRead);
    if(File.ReadAllText(current)!="model"||File.ReadAllText(original)!="model")throw new Exception("Discovery changed model bytes");
    Console.WriteLine("PASS: Native associated drawing discovery "+mode);
   }
  }
  finally{rootField.SetValue(null,oldRoot);bindings.SetValue(null,oldBindings);Directory.Delete(folder,true);}
 }
 sealed class Proxy:RealProxy
 {
  readonly Func<IMethodCallMessage,object> callback;
  public Proxy(System.Type type,Func<IMethodCallMessage,object> callback):base(type){this.callback=callback;}
  public override IMessage Invoke(IMessage message){var call=(IMethodCallMessage)message;try{var result=callback(call);return result as IMessage??new ReturnMessage(result,call.Args,call.ArgCount,call.LogicalCallContext,call);}catch(Exception e){return new ReturnMessage(e,call);}}
 }
 sealed class Model:RealProxy,IRemotingTypeInfo
 {
  public string Path;public bool Dirty;public Action OnSave,OnConfigurationNames,OnPropertyRead;bool readOnly=true;readonly List<string> events;
  public Func<int> OnForceReleaseLocks;
  public Func<bool,string,bool,int> OnReloadOrReplace;
  public bool ReadOnly=>readOnly;
  readonly System.Type nativeType;readonly List<Delegate> modifyHandlers=new List<Delegate>();readonly List<Delegate> destroyHandlers=new List<Delegate>();readonly List<Delegate> reloadHandlers=new List<Delegate>();
  public int UpdateStamp=1,CopyError,SelectionCount=2,BlockingState;int heldSelection;public string MemoryPayload="current memory"; public string ActiveConfiguration="Default";
  public readonly Dictionary<string,string> MemoryProperties=new Dictionary<string,string>{{"物料名称","当前内存属性"}};
  public string TypeName{get=>nativeType.FullName;set{}}
  public bool CanCastTo(System.Type type,object obj)=>type.IsAssignableFrom(nativeType)||type.Name=="IModelDoc2"||type.Name=="ModelDoc2"
   ||Path.EndsWith(".SLDASM",StringComparison.OrdinalIgnoreCase)&&(type.Name=="IAssemblyDoc"||type.Name=="AssemblyDoc")
   ||type.Name==(Path.EndsWith(".SLDASM",StringComparison.OrdinalIgnoreCase)?"DAssemblyDocEvents_Event":Path.EndsWith(".SLDDRW",StringComparison.OrdinalIgnoreCase)?"DDrawingDocEvents_Event":"DPartDocEvents_Event");
  public void Modify(bool geometry=true){if(geometry)UpdateStamp++;Dirty=true;foreach(var handler in modifyHandlers.ToArray())handler.DynamicInvoke();}
  public void Hide(){foreach(var handler in destroyHandlers.ToArray())handler.DynamicInvoke(1);}
  public void Destroy(){foreach(var handler in destroyHandlers.ToArray())handler.DynamicInvoke(0);}
  public void Reload(){foreach(var handler in reloadHandlers.ToArray())handler.DynamicInvoke();}
  object Selection()=>new Proxy(nativeType.Assembly.GetType("SolidWorks.Interop.sldworks.SelectionMgr",true),call=>{
   if(call.MethodName=="GetSelectedObjectCount2")return SelectionCount;
   if(call.MethodName=="SuspendSelectionList"){heldSelection=SelectionCount;SelectionCount=0;return heldSelection==0?0:1;}
   if(call.MethodName=="ResumeSelectionList"){SelectionCount=heldSelection;return null;}
   throw new Exception(call.MethodName);
  }).GetTransparentProxy();
  object Extension()=>new Proxy(nativeType.Assembly.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true),call=>{
   if(call.MethodName=="get_CustomPropertyManager"){var read=OnPropertyRead;OnPropertyRead=null;read?.Invoke();var global=string.IsNullOrEmpty((string)call.Args[0]);return new Proxy(nativeType.Assembly.GetType("SolidWorks.Interop.sldworks.CustomPropertyManager",true),p=>{
    if(p.MethodName=="GetNames")return global?MemoryProperties.Keys.ToArray():new string[0];
    if(p.MethodName=="get_Count")return global?MemoryProperties.Count:0;
    if(p.MethodName=="Get6"){var name=(string)p.Args[0];var v=MemoryProperties[name];return new ReturnMessage(2,new object[]{name,true,v,v,false,false},6,p.LogicalCallContext,p);}
    throw new Exception("禁止写入内存属性："+p.MethodName);
   }).GetTransparentProxy();}
   if(call.MethodName=="ListExternalFileReferences2"){for(var i=0;i<call.Args.Length;i++)call.Args[i]=Array.Empty<object>();return null;}
   if(call.MethodName=="GetOLEObjects"||call.MethodName=="GetRenderMaterials")return Array.Empty<object>();
   if(call.MethodName=="GetOLEObjectCount")return 0;
   if(call.MethodName!="SaveAs3")throw new Exception("Unexpected snapshot API "+call.MethodName);
   if(SelectionCount!=0)throw new Exception("Snapshot could export selected bodies instead of the entire model");
   var options=(int)call.Args[2];if((options&2)==0||(options&(4|1024))!=0)throw new Exception("Snapshot attempted recursive source save");
   events.Add("copy:"+System.IO.Path.GetFileName(Path));call.Args[5]=CopyError;call.Args[6]=0;if(CopyError!=0)return false;
   File.WriteAllText((string)call.Args[0],MemoryPayload);Dirty=false;OnSave?.Invoke();return true;
  }).GetTransparentProxy();
  public Model(System.Type type,string path,bool dirty,List<string> events,bool readOnly=true):base(type){Path=path;Dirty=dirty;this.events=events;this.readOnly=readOnly;nativeType=type;}
  public override IMessage Invoke(IMessage message)
  {
   var call=(IMethodCallMessage)message;object value;
   switch(call.MethodName)
   {
    case "GetPathName":value=Path;break;
    case "GetTitle":value=System.IO.Path.GetFileName(Path);break;
    case "get_ConfigurationManager":value=new Proxy(nativeType.Assembly.GetType("SolidWorks.Interop.sldworks.ConfigurationManager",true),m=>m.MethodName=="get_ActiveConfiguration"?new Proxy(nativeType.Assembly.GetType("SolidWorks.Interop.sldworks.Configuration",true),c=>c.MethodName=="get_Name"?ActiveConfiguration:throw new Exception(c.MethodName)).GetTransparentProxy():throw new Exception(m.MethodName)).GetTransparentProxy();break;
    case "GetType":value=call.MethodBase is MethodInfo info&&info.ReturnType==typeof(System.Type)?(object)nativeType:Path.EndsWith(".SLDASM",StringComparison.OrdinalIgnoreCase)?2:Path.EndsWith(".SLDDRW",StringComparison.OrdinalIgnoreCase)?3:1;break;
    case "GetSaveFlag":value=Dirty;break;
    case "IsOpenedViewOnly":value=false;break;
    case "GetUpdateStamp":value=UpdateStamp;break;
    case "GetBlockingState":value=BlockingState;break;
    case "GetComponents":value=Array.Empty<object>();break;
    case "get_Visible":value=true;break;
    case "ForceReleaseLocks":value=OnForceReleaseLocks?.Invoke()??0;break;
    case "ReloadOrReplace" when OnReloadOrReplace!=null:
     value=OnReloadOrReplace((bool)call.Args[0],(string)call.Args[1],(bool)call.Args[2]);break;
    case "GetConfigurationNames":var configRead=OnConfigurationNames;OnConfigurationNames=null;configRead?.Invoke();value=new[]{"Default"};break;
    case "GetEquationMgr":case "GetDesignTable":case "FirstFeature":value=null;break;
    case "SetSaveFlag":Dirty=true;value=null;break;
    case "get_Extension":value=Extension();break;
    case "get_SelectionManager":value=Selection();break;
    case "get_FeatureManager":value=new Proxy(nativeType.Assembly.GetType("SolidWorks.Interop.sldworks.FeatureManager",true),m=>m.MethodName=="GetFeatures"?Array.Empty<object>():m.MethodName=="GetFeatureCount"?(object)0:throw new Exception(m.MethodName)).GetTransparentProxy();break;
    case "get_SketchManager":value=new Proxy(nativeType.Assembly.GetType("SolidWorks.Interop.sldworks.SketchManager",true),m=>m.MethodName=="GetSketchBlockDefinitions"?Array.Empty<object>():throw new Exception(m.MethodName)).GetTransparentProxy();break;
    case "add_ModifyNotify":modifyHandlers.Add((Delegate)call.Args[0]);value=null;break;
    case "remove_ModifyNotify":modifyHandlers.Remove((Delegate)call.Args[0]);value=null;break;
    case "add_DestroyNotify2":destroyHandlers.Add((Delegate)call.Args[0]);value=null;break;
    case "remove_DestroyNotify2":destroyHandlers.Remove((Delegate)call.Args[0]);value=null;break;
    case "add_FileReloadNotify":reloadHandlers.Add((Delegate)call.Args[0]);value=null;break;
    case "remove_FileReloadNotify":reloadHandlers.Remove((Delegate)call.Args[0]);value=null;break;
    case "IsOpenedReadOnly":value=readOnly;break;
    case "SetReadOnlyState":readOnly=(bool)call.Args[0];value=true;break;
    case "Save3":
     if(readOnly||(File.GetAttributes(Path)&FileAttributes.ReadOnly)!=0)return new ReturnMessage(new IOException("Regression: Save3 called while read-only"),call);
     events.Add("save:"+System.IO.Path.GetFileName(Path));Dirty=false;OnSave?.Invoke();call.Args[1]=0;call.Args[2]=0;value=true;break;
    default:return new ReturnMessage(new Exception("Unexpected model call "+call.MethodName),call);
   }
   return new ReturnMessage(value,call.Args,call.ArgCount,call.LogicalCallContext,call);
  }
 }
 sealed class Handler:HttpMessageHandler
 {
  readonly List<object> nodes;readonly Guid project,session;readonly List<string> events;readonly bool denied;
  public Handler(List<object> nodes,Guid project,Guid session,List<string> events,bool denied){this.nodes=nodes;this.project=project;this.session=session;this.events=events;this.denied=denied;}
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
  {
    if(request.RequestUri.AbsolutePath.EndsWith("/versions"))
    {
     var source=nodes.Single(n=>request.RequestUri.AbsolutePath.Contains(((Guid)Get(n,"DocumentId")).ToString()));
     return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(new JavaScriptSerializer().Serialize(new[]{LinkedVersion(source,LinkedSnapshot(source))}))});
    }
   if(!request.RequestUri.AbsolutePath.EndsWith("/checkout"))throw new Exception("Unexpected business write "+request.RequestUri.AbsolutePath);
   var node=nodes.Single(n=>request.RequestUri.AbsolutePath.Contains(((Guid)Get(n,"DocumentId")).ToString()));
   events.Add("checkout:"+(string)Get(node,"FileName"));
   var json=denied?"{\"message\":\"图档正在由其他人编辑\"}":new JavaScriptSerializer().Serialize(new{id=Get(node,"DocumentId"),projectId=project,fileName=Get(node,"FileName"),checkedOutBy="tester",checkoutSessionId=session,revision=new{display="A"}});
   return Task.FromResult(new HttpResponseMessage(denied?HttpStatusCode.Conflict:HttpStatusCode.OK){Content=new StringContent(json)});
  }
 }
 static System.Type Type(string name)=>assembly.GetType("Upton.Pdm.SolidWorks."+name,true);
 static object New(string name,params object[] args)
 {
  var instance=Activator.CreateInstance(Type(name),Flags&~BindingFlags.Static,null,args,null);
  if(name=="PdmAddin")
  {
   // Business regressions use owned fake CAD copies; real native processes are
   // exercised by Pdm.NativeIsolationAcceptance against the same candidate.
   var provider=Type(name).GetField("nativeIsolationProvider",Flags);
   if(provider!=null)
   {
    var parameters=provider.FieldType.GetMethod("Invoke").GetParameters().Select(p=>System.Linq.Expressions.Expression.Parameter(p.ParameterType,p.Name)).ToArray();
    var workspace=Type("ArchiveNativeCopyWorkspace");var constructor=workspace.GetConstructors(Flags).Single(c=>c.GetParameters().Length==5);
    var appType=Type(name).GetField("application",Flags).FieldType;
    var reader=ArchiveNativeMock(appType,call=>call.MethodName=="GetType"?appType:call.MethodName=="GetDocuments"?new object[0]:call.MethodName=="get_ActiveDoc"?null:throw new Exception("独立读取器不应访问用户会话："+call.MethodName));
    var app=System.Linq.Expressions.Expression.Constant(reader,appType);
    var created=System.Linq.Expressions.Expression.New(constructor,app,parameters[0],parameters[1],System.Linq.Expressions.Expression.Constant(null,typeof(string)),parameters[2]);
    var completed=System.Linq.Expressions.Expression.Call(typeof(Task).GetMethod("FromResult").MakeGenericMethod(workspace),created);
    provider.SetValue(instance,System.Linq.Expressions.Expression.Lambda(provider.FieldType,completed,parameters).Compile());
   }
  }
  return instance;
 }
 static PropertyInfo Property(object o,string name)=>o.GetType().GetProperty(name,Flags);
 static object Get(object o,string name)=>Property(o,name).GetValue(o);
 static void Set(object o,string name,object value)=>Property(o,name).SetValue(o,value);
 static object Field(object o,string name)=>o.GetType().GetField(name,Flags).GetValue(o);
 static void SetField(object o,string name,object value)=>o.GetType().GetField(name,Flags).SetValue(o,value);
}
