// Picks the backend: the TV (window.tizen) or the desktop mock.

import type { Esp32Config, Esp32Message, Esp32Metrics, Esp32Status } from '@ambilight/protocol';
import type { Backend, Esp32Api, PlatformApi, ServiceApi } from './api';
import { createMock, readMockState } from './mock';
import { createServiceClient } from './service';

/**
 * The lighting settings live in the TV service, which drives the WLED controller
 * (tv/service/ControllerApi.cs). The screens still talk in the ESP32 API's shape, so the
 * client is the same for every host: the service has one set of settings.
 */
function serviceController(service: ServiceApi): Esp32Api {
  const c = service.controller;
  const message = (op: Parameters<ServiceApi['controller']>[0]) => (body?: object) => c(op, body) as Promise<Esp32Message>;
  const client = {
    getStatus: () => c('status') as Promise<Esp32Status>,
    getConfig: () => c('config') as Promise<Esp32Config>,
    getMetrics: () => c('metrics') as Promise<Esp32Metrics>,
    saveLeds: message('save-leds'),
    saveMode: message('save-mode'),
    savePower: message('save-power'),
    saveCalibration: message('save-calibration'),
    previewCalibration: message('preview-calibration'),
    identify: () => c('identify') as Promise<Esp32Message>,
  };
  return () => client;
}

function tizenPlatform(tz: TizenApi.Tizen): PlatformApi {
  return {
    appVersion() {
      try {
        return tz.application.getCurrentApplication().appInfo.version || null;
      } catch {
        return null;
      }
    },
    modelName() {
      try {
        const name = tz.systeminfo.getCapability('http://tizen.org/system/model_name');
        return typeof name === 'string' && name ? name : null;
      } catch {
        return null;
      }
    },
    exit() {
      tz.application.getCurrentApplication().exit();
    },
  };
}

export function createBackend(): Backend {
  const tz = window.tizen;
  if (!tz) return createMock(readMockState(location.search));
  const service = createServiceClient(tz);
  return { service, esp32: serviceController(service), platform: tizenPlatform(tz) };
}

export type { Backend, ServiceLink } from './api';
