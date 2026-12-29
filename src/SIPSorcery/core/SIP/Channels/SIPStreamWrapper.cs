//-----------------------------------------------------------------------------
// Filename: SIPStreamWrapper.cs
//
// Description: Helper class for Stream with a thread-safe function WriteAsync.
//
// Author(s):
// Steffen Liersch (https://www.steffen-liersch.de/)
//
// History:
// 20 Feb 2023	Steffen Liersch           Created
//
// License: 
// BSD 3-Clause "New" or "Revised" License, see included LICENSE.md file.
//-----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using SIPSorcery.Sys;

namespace SIPSorcery.SIP
{
    public sealed class SIPStreamWrapper : IDisposable
    {
        private readonly object m_syncRoot = new object();
        private readonly Queue<Request> m_pendingRequests = new Queue<Request>();
        private readonly Stream m_stream;
        private bool m_isInProgress;

        public SIPStreamWrapper(Stream stream) => m_stream = stream ?? throw new ArgumentNullException(nameof(stream));

        public void Dispose() => m_stream.Dispose();

        public IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback callback, object state)
          => m_stream.BeginRead(buffer, offset, count, callback, state);

        public int EndRead(IAsyncResult asyncResult) => m_stream.EndRead(asyncResult);

        public Task WriteAsync(byte[] buffer, int offset, int count)
            => WriteAsync(buffer.AsMemory(offset, count), null);

        /// <summary>
        /// Copies data and queues a write to the stream.
        /// </summary>
        /// <param name="buffer">The data to copy and write.</param>
        /// <returns>A task that completes when the write finishes.</returns>
        public Task WriteAsync(ReadOnlySpan<byte> buffer)
        {
            var (memory, owner) = BufferUtils.RentCopy(buffer);
            return WriteAsync(memory, owner);
        }

        /// <summary>
        /// Queues a write using a pooled copy and disposes its owner after copying.
        /// </summary>
        /// <param name="buffer">The data to write.</param>
        /// <param name="memoryOwner">The optional owner of the buffer, transferred to this method.</param>
        /// <returns>A task that completes when the write finishes.</returns>
        public Task WriteAsync(ReadOnlyMemory<byte> buffer, IDisposable memoryOwner)
        {
            using var owner = memoryOwner;
            var rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
            Task task = null;
            var startWrite = false;
            try
            {
                buffer.Span.CopyTo(rented);
                lock (m_syncRoot)
                {
                    if (m_isInProgress)
                    {
                        var req = new Request(rented, 0, buffer.Length);
                        m_pendingRequests.Enqueue(req);
                        task = req.Task;
                    }
                    else
                    {
                        m_isInProgress = true;
                        startWrite = true;
                    }
                }

                if (task is null)
                {
                    task = m_stream.WriteAsync(rented, 0, buffer.Length);
                }
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
                if (startWrite)
                {
                    TrySendNextFromQueue();
                }
                throw;
            }

            var completion = CompleteAsync(task, rented);
            if (startWrite)
            {
                _ = task.ContinueWith(x => TrySendNextFromQueue(), TaskContinuationOptions.RunContinuationsAsynchronously);
            }
            return completion;

            // Releases the copied buffer after the stream write finishes.
            static async Task CompleteAsync(Task task, byte[] rented)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented, clearArray: true);
                }
            }
        }

        private void TrySendNextFromQueue()
        {
            Request request;
            lock (m_syncRoot)
            {
                if (m_pendingRequests.Count <= 0)
                {
                    m_isInProgress = false;
                    return;
                }

                request = m_pendingRequests.Dequeue();
            }

            Task task;
            try
            {
                task = m_stream.WriteAsync(request.Buffer, request.Offset, request.Count);
            }
            catch (Exception ex)
            {
                task = Task.FromException(ex);
            }
            task.ContinueWith(x => HandleEndOfQueuedRequest(request, task));
            // TaskContinuationOptions.RunContinuationsAsynchronously is not necessary here!
        }

        private void HandleEndOfQueuedRequest(Request request, Task task)
        {
            request.SetStatus(task);
            TrySendNextFromQueue();
        }

        private class Request
        {
            public readonly byte[] Buffer;
            public readonly int Offset;
            public readonly int Count;

            public Task Task => m_tcs.Task;
            private readonly TaskCompletionSource<bool> m_tcs;

            /// <summary>
            /// Creates a request for a queued stream write.
            /// </summary>
            /// <param name="buffer">The array to write when the request reaches the queue head.</param>
            /// <param name="offset">The position of the data in the array.</param>
            /// <param name="count">The number of bytes to write.</param>
            public Request(byte[] buffer, int offset, int count)
            {
                Buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
                Offset = offset;
                Count = count;
                m_tcs = new TaskCompletionSource<bool>();
            }

            public void SetStatus(Task task)
            {
                AggregateException e = task.Exception;
                if (e != null)
                {
                    m_tcs.SetException(e);
                }
                else
                {
                    m_tcs.SetResult(true);
                }
            }
        }
    }
}