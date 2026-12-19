using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace TrackpadForceClick
{
    internal static class PreviewSta
    {
        private static readonly SemaphoreSlim Graphics = new SemaphoreSlim(2, 2), RemoteGraphics = new SemaphoreSlim(2, 2);
        internal static T Draw<T>(CancellationToken token, Func<CancellationToken, T> render, int networkTimeout = PreviewNetwork.TotalReadMs)
        {
            return Render(PreviewNetwork.IsReading ? RemoteGraphics : Graphics, "TrackpadForceClick.Drawing", token, render, networkTimeout);
        }

        private const int QueueWaitMs = 1200, RenderWaitMs = 5000;

        private sealed class Result<T>
        {
            internal T Value;
            internal ExceptionDispatchInfo Failure;
        }

        internal static T Render<T>(SemaphoreSlim slot, string threadName, CancellationToken token,
            Func<CancellationToken, T> render, int networkTimeout = PreviewNetwork.TotalReadMs)
        {
            bool network = PreviewNetwork.IsReading;
            if (networkTimeout < 0) networkTimeout = PreviewNetwork.TotalReadMs;
            if (!slot.Wait(QueueWaitMs, token)) throw new TimeoutException();
            var completion = new TaskCompletionSource<Result<T>>();
            CancellationTokenSource budget = null;
            try
            {
                budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                budget.CancelAfter(network ? networkTimeout : RenderWaitMs);
                var worker = new Thread(delegate() {
                    var result = new Result<T>();
                    try
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        result.Value = render(budget.Token);
                    }
                    catch (Exception ex) { result.Failure = ExceptionDispatchInfo.Capture(ex); }
                    finally
                    {
                        try
                        {
                            var dispatcher = Dispatcher.FromThread(Thread.CurrentThread);
                            if (dispatcher != null && !dispatcher.HasShutdownStarted) dispatcher.InvokeShutdown();
                        }
                        catch (Exception ex)
                        {
                            if (result.Failure == null) result.Failure = ExceptionDispatchInfo.Capture(ex);
                        }
                        finally
                        {
                            budget.Dispose();
                            // Keep the slot with the worker until it actually exits.
                            slot.Release();
                            completion.SetResult(result);
                        }
                    }
                }) { IsBackground = true, Name = threadName };
                worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
            }
            catch
            {
                if (budget != null) budget.Dispose();
                slot.Release();
                throw;
            }
            if (!completion.Task.Wait(network ? networkTimeout : RenderWaitMs, token)) throw new TimeoutException();
            token.ThrowIfCancellationRequested();
            var finished = completion.Task.Result;
            if (finished.Failure != null)
            {
                if (finished.Failure.SourceException is OperationCanceledException) throw new TimeoutException();
                finished.Failure.Throw();
            }
            return finished.Value;
        }
    }
}
