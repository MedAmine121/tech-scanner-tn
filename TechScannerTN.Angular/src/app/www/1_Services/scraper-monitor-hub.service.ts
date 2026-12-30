import { Injectable, inject, signal } from '@angular/core';
import { HubConnection, HubConnectionBuilder, HubConnectionState, LogLevel } from '@microsoft/signalr';
import { environment } from '../../../environments/environment';
import { AuthService } from './auth.service';
import { ScraperMonitorOverviewDto } from '../2_Models/dtos/scraper-monitor.dto';

export type MonitorConnectionState = 'disconnected' | 'connecting' | 'connected' | 'reconnecting' | 'error';

@Injectable({
  providedIn: 'root'
})
export class ScraperMonitorHubService {
  private readonly authService = inject(AuthService);
  private connection: HubConnection | null = null;
  private startPromise: Promise<void> | null = null;

  readonly connectionState = signal<MonitorConnectionState>('disconnected');
  readonly lastError = signal<string | null>(null);
  readonly latestOverview = signal<ScraperMonitorOverviewDto | null>(null);

  connect(): Promise<void> {
    if (this.connection && this.connection.state === HubConnectionState.Connected) {
      return Promise.resolve();
    }

    if (this.startPromise) {
      return this.startPromise;
    }

    if (!this.connection) {
      const hubUrl = `${environment.apiUrl.replace(/\/$/, '')}/hubs/scraper-monitor`;
      this.connection = new HubConnectionBuilder()
        .withUrl(hubUrl, {
          accessTokenFactory: () => this.authService.getToken() ?? ''
        })
        .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
        .configureLogging(LogLevel.Warning)
        .build();

      this.connection.on('ScraperStatusUpdated', (overview: ScraperMonitorOverviewDto) => {
        this.latestOverview.set(overview);
        this.lastError.set(null);
      });

      this.connection.onreconnecting((err) => {
        this.connectionState.set('reconnecting');
        this.lastError.set(err?.message ?? 'SignalR reconnecting...');
      });

      this.connection.onreconnected(() => {
        this.connectionState.set('connected');
        this.lastError.set(null);
        void this.requestSnapshot();
      });

      this.connection.onclose((err) => {
        if (err) {
          this.connectionState.set('error');
          this.lastError.set(err.message);
        } else {
          this.connectionState.set('disconnected');
        }
      });
    }

    this.connectionState.set('connecting');
    this.lastError.set(null);

    this.startPromise = this.connection
      .start()
      .then(() => {
        this.connectionState.set('connected');
        this.lastError.set(null);
      })
      .catch((err: unknown) => {
        const message = err instanceof Error ? err.message : 'Unable to establish SignalR connection.';
        this.connectionState.set('error');
        this.lastError.set(message);
      })
      .finally(() => {
        this.startPromise = null;
      });

    return this.startPromise;
  }

  async requestSnapshot(): Promise<void> {
    if (this.connection && this.connection.state === HubConnectionState.Connected) {
      try {
        await this.connection.invoke('RequestSnapshot');
      } catch (err: unknown) {
        const message = err instanceof Error ? err.message : 'Failed to request live snapshot.';
        this.lastError.set(message);
      }
    }
  }

  async disconnect(): Promise<void> {
    if (this.connection) {
      const conn = this.connection;
      this.connection = null;
      try {
        await conn.stop();
      } catch {
        // Ignore stop errors during teardown.
      }
    }
    this.startPromise = null;
    this.connectionState.set('disconnected');
  }
}
