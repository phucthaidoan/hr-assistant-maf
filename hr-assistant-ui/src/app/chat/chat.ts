import { Component, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { environment } from '../../environments/environment';

interface SourceCitation {
  document: string;
  section: string;
}

interface AskResponse {
  answer: string;
  sources: SourceCitation[];
}

interface ChatMessage {
  role: 'user' | 'assistant';
  text: string;
  sources?: SourceCitation[];
  isError?: boolean;
}

type ConnectionStatus = 'unknown' | 'online' | 'offline';

/**
 * Single chat component: text input, message list, and a "Sources" list under each assistant
 * message showing which HR policy document/section the answer was grounded in. Calls
 * POST /api/ask on HrAssistant.Api and shows a loading state while waiting.
 */
@Component({
  selector: 'app-chat',
  standalone: true,
  imports: [FormsModule],
  templateUrl: './chat.html',
  styleUrl: './chat.css',
})
export class Chat {
  // environment.ts (dev) points at HrAssistant.Api's default HTTPS dev URL; environment.prod.ts
  // is rewritten to the deployed App Service URL by deployment/azure/deploy.sh before the
  // production build runs.
  private readonly apiOrigin = environment.apiOrigin;
  private readonly apiUrl = `${this.apiOrigin}/api/ask`;

  protected readonly maxQuestionLength = 500;

  // No longer user-editable in the UI (see chat.html) — fixed demo values still sent to the API,
  // which logs them via UsageLoggingFilter. Wire these to real auth/org context if this ever
  // grows beyond a demo.
  private readonly userId = 'demo-user';
  private readonly department = 'HR';

  protected question = '';

  protected readonly messages = signal<ChatMessage[]>([]);
  protected readonly isLoading = signal(false);
  // Reflects real request outcomes rather than a decorative "always online" badge — starts
  // unknown until the first /api/ask call actually succeeds or fails.
  protected readonly connectionStatus = signal<ConnectionStatus>('unknown');

  // Header window controls. Minimize collapses the card to just the header; maximize expands
  // the message area to use more of the viewport. Independent toggles, not mutually exclusive.
  protected readonly isMinimized = signal(false);
  protected readonly isMaximized = signal(false);

  protected toggleMinimize(): void {
    this.isMinimized.update((v) => !v);
  }

  protected toggleMaximize(): void {
    this.isMaximized.update((v) => !v);
  }

  constructor(private readonly http: HttpClient) {}

  // Matches the /source-docs static file mapping in HrAssistant.Api/Program.cs, which serves
  // sourceDocument filenames exactly as ingested by HrAssistant.Ingestion.
  protected sourceUrl(document: string): string {
    return `${this.apiOrigin}/source-docs/${encodeURIComponent(document)}`;
  }

  protected ask(): void {
    const question = this.question.trim();
    if (!question || this.isLoading()) {
      return;
    }

    this.messages.update((msgs) => [...msgs, { role: 'user', text: question }]);
    this.question = '';
    this.isLoading.set(true);

    this.http
      .post<AskResponse>(this.apiUrl, {
        question,
        userId: this.userId,
        department: this.department,
      })
      .subscribe({
        next: (response) => {
          this.messages.update((msgs) => [
            ...msgs,
            { role: 'assistant', text: response.answer, sources: response.sources },
          ]);
          this.isLoading.set(false);
          this.connectionStatus.set('online');
        },
        error: (err: HttpErrorResponse) => {
          this.messages.update((msgs) => [
            ...msgs,
            {
              role: 'assistant',
              text: `Couldn't reach the HR assistant API (${err.status || 'network error'}). Is HrAssistant.Api running on ${this.apiUrl}?`,
              isError: true,
            },
          ]);
          this.isLoading.set(false);
          this.connectionStatus.set('offline');
        },
      });
  }
}
