import { HttpClient } from '@angular/common/http';
import { Injectable } from '@angular/core';
import { Observable } from 'rxjs';

export interface JobStatus {
  id: string;
  type: 'ingest' | 'query';
  status: 'queued' | 'processing' | 'completed' | 'failed';
  result?: { ingested: number } | QueryResult;
  error?: string;
}

export interface QueryResult {
  answer: string;
  sources: string[];
  numContexts: number;
}

@Injectable({ providedIn: 'root' })
export class RagApiService {
  private readonly baseUrl = '/api';

  constructor(private readonly http: HttpClient) {}

  ingest(file: File): Observable<{ jobId: string }> {
    const body = new FormData();
    body.append('file', file, file.name);
    return this.http.post<{ jobId: string }>(`${this.baseUrl}/ingest`, body);
  }

  query(question: string, topK: number): Observable<{ jobId: string }> {
    return this.http.post<{ jobId: string }>(`${this.baseUrl}/query`, { question, topK });
  }

  getJob(jobId: string): Observable<JobStatus> {
    return this.http.get<JobStatus>(`${this.baseUrl}/jobs/${jobId}`);
  }
}
