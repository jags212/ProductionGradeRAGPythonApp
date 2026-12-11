import { HttpErrorResponse } from '@angular/common/http';
import { Component } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { JobStatus, QueryResult, RagApiService } from './rag-api.service';

@Component({
  selector: 'app-root',
  imports: [],
  templateUrl: './app.html',
  styleUrl: './app.scss',
})
export class App {
  selectedFile: File | null = null;
  question = '';
  topK = 5;
  busyAction: 'upload' | 'query' | null = null;
  statusMessage = '';
  uploadMessage = '';
  errorMessage = '';
  queryResult: QueryResult | null = null;

  constructor(private readonly api: RagApiService) {}

  onFileChange(event: Event): void {
    const input = event.target as HTMLInputElement;
    this.selectedFile = input.files?.[0] ?? null;
    this.uploadMessage = '';
    this.errorMessage = '';
  }

  onQuestionChange(event: Event): void {
    this.question = (event.target as HTMLTextAreaElement).value;
    this.errorMessage = '';
  }

  onTopKChange(event: Event): void {
    const value = Number((event.target as HTMLInputElement).value);
    this.topK = Math.min(20, Math.max(1, Number.isFinite(value) ? Math.trunc(value) : 5));
  }

  formatFileSize(bytes: number): string {
    return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
  }

  async uploadPdf(): Promise<void> {
    if (!this.selectedFile) {
      return;
    }

    this.busyAction = 'upload';
    this.statusMessage = 'Uploading…';
    this.errorMessage = '';
    this.uploadMessage = '';

    try {
      const { jobId } = await firstValueFrom(this.api.ingest(this.selectedFile));
      this.statusMessage = 'Indexing document…';
      const job = await this.waitForJob(jobId);
      const ingested = job.result && 'ingested' in job.result ? job.result.ingested : 0;
      this.uploadMessage = `Indexed ${ingested} text chunk(s) from ${this.selectedFile.name}.`;
      this.selectedFile = null;
    } catch (error) {
      this.errorMessage = this.getErrorMessage(error);
    } finally {
      this.busyAction = null;
      this.statusMessage = '';
    }
  }

  async askQuestion(): Promise<void> {
    const question = this.question.trim();
    if (!question) {
      return;
    }

    this.busyAction = 'query';
    this.statusMessage = 'Searching your documents…';
    this.errorMessage = '';
    this.queryResult = null;

    try {
      const { jobId } = await firstValueFrom(this.api.query(question, this.topK));
      this.statusMessage = 'Generating an answer…';
      const job = await this.waitForJob(jobId);
      this.queryResult = job.result && 'answer' in job.result ? job.result : null;
    } catch (error) {
      this.errorMessage = this.getErrorMessage(error);
    } finally {
      this.busyAction = null;
      this.statusMessage = '';
    }
  }

  private async waitForJob(jobId: string): Promise<JobStatus> {
    for (let attempt = 0; attempt < 240; attempt += 1) {
      const job = await firstValueFrom(this.api.getJob(jobId));
      if (job.status === 'completed') {
        return job;
      }
      if (job.status === 'failed') {
        throw new Error(job.error || 'The background job failed.');
      }
      await new Promise((resolve) => setTimeout(resolve, 750));
    }

    throw new Error('The operation is taking longer than expected. Check the server status and try again.');
  }

  private getErrorMessage(error: unknown): string {
    if (error instanceof HttpErrorResponse) {
      const detail = error.error?.error;
      return typeof detail === 'string' ? detail : `The request failed (${error.status}).`;
    }
    return error instanceof Error ? error.message : 'An unexpected error occurred.';
  }
}
