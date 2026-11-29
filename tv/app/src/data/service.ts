// Client of the TV service's local message port (tv/service/StatusPort.cs): IPC between the
// two apps of the package on the TV, nothing leaves the device. The messages are built and
// read by @ambilight/protocol (protocol/schemas/service); this file is the Tizen glue:
// the ports, the reply timeouts and the AppControl launch.
//
// Requests carry the launcher's own port (constants.messagePort.uiPort) as the reply port.

import {
  type MessagePortDataItem, type ServiceCommandResult, type ServiceReply,
  buildCommandRequest, buildSetCaptureRequest, buildSetOutputsRequest, buildStatusRequest, constants, parseServiceReply,
} from '@ambilight/protocol';
import type { ServiceApi, ServiceLink } from './api';

const { serviceAppId } = constants.tvApp;
const { servicePort, uiPort } = constants.messagePort;
/** The port is there but the service does not answer. */
const NO_REPLY_MS = 3000;
const COMMAND_TIMEOUT_MS = 3000;

interface PendingController {
  id: string;
  resolve: (data: unknown) => void;
  reject: (e: Error) => void;
  timer: number;
}

interface PendingCommand {
  id: string;
  resolve: (r: ServiceCommandResult) => void;
  timer: number;
}

export function createServiceClient(tz: TizenApi.Tizen): ServiceApi {
  const listeners = new Set<(link: ServiceLink) => void>();
  const pending: PendingCommand[] = [];
  const pendingController = new Map<string, PendingController>();
  let nextId = 1;
  let localPort: TizenApi.LocalMessagePort | null = null;
  let portError = '';
  let waitingSince = 0; // first unanswered status request, 0 when the last one was answered

  const emit = (link: ServiceLink) => listeners.forEach((cb) => cb(link));

  // A reply carries the id of its request. A reply without one comes from a service that
  // predates ids and answers in request order: it settles the oldest command. A reply whose
  // id is no longer pending (it timed out) is dropped instead of answering another command.
  const settle = (id: string | null, result: ServiceCommandResult) => {
    const i = id === null ? 0 : pending.findIndex((p) => p.id === id);
    if (i < 0 || i >= pending.length) return;
    const [p] = pending.splice(i, 1);
    clearTimeout(p.timer);
    p.resolve(result);
  };

  try {
    localPort = tz.messageport.requestLocalMessagePort(uiPort);
    localPort.addMessagePortListener((data) => {
      // A reply to a controller request (lighting settings, tv/service/ControllerApi.cs).
      const controller = data.find((item) => item.key === 'controller');
      if (controller) {
        const id = data.find((item) => item.key === 'id')?.value;
        const p = typeof id === 'string' ? pendingController.get(id) : undefined;
        if (!p) return;
        pendingController.delete(p.id);
        clearTimeout(p.timer);
        try {
          const reply = JSON.parse(String(controller.value)) as { ok: boolean; error: string | null; data: unknown };
          if (reply.ok) p.resolve(reply.data);
          else p.reject(new Error(reply.error ?? 'The service refused the request'));
        } catch (e) {
          p.reject(new Error(`Bad reply from the service: ${e instanceof Error ? e.message : String(e)}`));
        }
        return;
      }
      let reply: ServiceReply | null;
      try {
        reply = parseServiceReply(data);
      } catch (e) {
        console.warn('Bad reply from the service', e);
        // A malformed result can't be matched to its command; that command times out.
        return;
      }
      if (reply?.kind === 'status') {
        waitingSince = 0;
        emit({ kind: 'up', status: reply.status });
      } else if (reply?.kind === 'result') {
        settle(reply.id, reply.result);
      }
    });
  } catch (e) {
    portError = e instanceof Error ? e.message : String(e);
  }

  // Throws NotFoundError while the service (or its port) is not up.
  const remote = () => tz.messageport.requestRemoteMessagePort(serviceAppId, servicePort);

  // One command request with a fresh id; resolves with the reply that carries that id.
  const send = (build: (id: string) => MessagePortDataItem[]) =>
    new Promise<ServiceCommandResult>((resolve) => {
      if (!localPort) return resolve({ ok: false, error: 'Message ports are unavailable' });
      let port: TizenApi.RemoteMessagePort;
      try {
        port = remote();
      } catch {
        return resolve({ ok: false, error: 'The service is not running' });
      }
      const entry: PendingCommand = {
        id: String(nextId++),
        resolve,
        timer: window.setTimeout(() => {
          const i = pending.indexOf(entry);
          if (i >= 0) pending.splice(i, 1);
          resolve({ ok: false, error: 'The service did not answer' });
        }, COMMAND_TIMEOUT_MS),
      };
      pending.push(entry);
      try {
        port.sendMessage(build(entry.id), localPort);
      } catch (e) {
        clearTimeout(entry.timer);
        pending.splice(pending.indexOf(entry), 1);
        resolve({ ok: false, error: e instanceof Error ? e.message : String(e) });
      }
    });

  return {
    subscribe(cb) {
      listeners.add(cb);
      return () => listeners.delete(cb);
    },

    requestStatus() {
      if (!localPort) {
        emit({ kind: 'down', reason: 'unavailable', detail: portError });
        return;
      }
      let port: TizenApi.RemoteMessagePort;
      try {
        port = remote();
      } catch {
        waitingSince = 0;
        emit({ kind: 'down', reason: 'not-running' });
        return;
      }
      try {
        port.sendMessage(buildStatusRequest(), localPort);
      } catch (e) {
        emit({ kind: 'down', reason: 'not-responding', detail: e instanceof Error ? e.message : String(e) });
        return;
      }
      const now = Date.now();
      if (!waitingSince) waitingSince = now;
      else if (now - waitingSince > NO_REPLY_MS) emit({ kind: 'down', reason: 'not-responding' });
    },

    controller(op, body) {
      return new Promise<unknown>((resolve, reject) => {
        if (!localPort) return reject(new Error('Message ports are unavailable'));
        let port: TizenApi.RemoteMessagePort;
        try {
          port = remote();
        } catch {
          return reject(new Error('The service is not running'));
        }
        const id = `c${nextId++}`;
        const timer = window.setTimeout(() => {
          pendingController.delete(id);
          reject(new Error('The service did not answer'));
        }, COMMAND_TIMEOUT_MS);
        pendingController.set(id, { id, resolve, reject, timer });
        const items: MessagePortDataItem[] = [
          { key: 'request', value: 'controller' },
          { key: 'op', value: op },
          { key: 'id', value: id },
        ];
        if (body !== undefined) items.push({ key: 'body', value: JSON.stringify(body) });
        try {
          port.sendMessage(items, localPort);
        } catch (e) {
          clearTimeout(timer);
          pendingController.delete(id);
          reject(e instanceof Error ? e : new Error(String(e)));
        }
      });
    },

    command: (command) => send((id) => buildCommandRequest(command, { id })),
    setOutputs: (outputs) => send((id) => buildSetOutputsRequest(outputs, { id })),
    setCapture: (capture) => send((id) => buildSetCaptureRequest(capture, { id })),

    start() {
      return new Promise<void>((resolve, reject) => {
        try {
          const control = new tz.ApplicationControl(
            'http://tizen.org/appcontrol/operation/default',
            null, null, null,
            [new tz.ApplicationControlData('command', ['start'])],
          );
          tz.application.launchAppControl(control, serviceAppId, () => resolve(), (err) => reject(new Error(err.message)));
        } catch (e) {
          reject(e instanceof Error ? e : new Error(String(e)));
        }
      });
    },
  };
}
