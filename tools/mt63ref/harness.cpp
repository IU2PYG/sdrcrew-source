// Reference harness around the ORIGINAL fldigi MT63 code (GPL-3): tx <bw> <long> <center> <text> <out.wav> | rx <bw> <long> <center> <in.wav> [integ]
#include <cstdio>
#include <cstring>
#include <cstdlib>
#include <vector>
#include <string>
#include "dsp.h"
#include "mt63base.h"

static void wavhead(FILE*f,int n){int r=8000;short s=1;int v;fwrite("RIFF",1,4,f);v=36+n*2;fwrite(&v,4,1,f);fwrite("WAVEfmt ",1,8,f);v=16;fwrite(&v,4,1,f);fwrite(&s,2,1,f);fwrite(&s,2,1,f);fwrite(&r,4,1,f);v=16000;fwrite(&v,4,1,f);s=2;fwrite(&s,2,1,f);s=16;fwrite(&s,2,1,f);fwrite("data",1,4,f);v=n*2;fwrite(&v,4,1,f);}

int main(int argc,char**argv){
  if(argc<6) return 1;
  std::string mode=argv[1]; int bw=atoi(argv[2]); int lng=atoi(argv[3]); double center=atof(argv[4]);
  if(mode=="tx"){
    std::string text=argv[5]; const char*out=argv[6]; int idle=argc>7?atoi(argv[7]):40;
    MT63tx tx; tx.Preset(center,bw,lng); if(tx.Preset(center,bw,lng)){fprintf(stderr,"preset failed\n");return 2;}
    std::vector<double> all; all.insert(all.end(),8000,0.0);
    auto send=[&](int c){ tx.SendChar((char)c); for(int i=0;i<tx.Comb.Output.Len;i++) all.push_back(tx.Comb.Output.Data[i]); };
    for(int i=0;i<tx.DataInterleave;i++) send(0);
    for(char c: text) send(c);
    for(int i=0;i<idle+tx.DataInterleave+4;i++) send(0);
    tx.SendJam(); for(int i=0;i<tx.Comb.Output.Len;i++) all.push_back(tx.Comb.Output.Data[i]);
    all.insert(all.end(),16000,0.0);
    double mx=0; for(double v:all) if(fabs(v)>mx) mx=fabs(v);
    FILE*f=fopen(out,"wb"); wavhead(f,(int)all.size());
    for(double v:all){ short s=(short)lrint(v/mx*12000.0); fwrite(&s,2,1,f);} fclose(f); return 0;
  } else {
    const char*in=argv[5]; int integ=argc>6?atoi(argv[6]):16;
    FILE*f=fopen(in,"rb"); fseek(f,44,SEEK_SET); std::vector<short> pcm; short s; while(fread(&s,2,1,f)==1) pcm.push_back(s); fclose(f);
    MT63rx rx; if(rx.Preset(center,bw,lng,integ)){fprintf(stderr,"preset failed\n");return 2;}
    double_buff buf; size_t n=pcm.size(); long total=0;
    for(size_t o=0;o<n;o+=1024){ int len=(int)std::min<size_t>(1024,n-o); buf.EnsureSpace(len); for(int i=0;i<len;i++) buf.Data[i]=pcm[o+i]/32768.0; buf.Len=len; rx.Process(&buf);
      for(int i=0;i<rx.Output.Len;i++){ int c=(unsigned char)rx.Output.Data[i]; printf("%d,%d,%.3f,%.1f\n",rx.SYNC_LockStatus(),c,rx.FEC_SNR(),rx.TotalFreqOffset()); total++; } }
    return 0;
  }
}
