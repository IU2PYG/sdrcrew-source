using System;

namespace SDRCrew.Web.Services.Satellite;

// Parte generata a partire dalla routine di correzione finale del decodificatore BPE:
// quando il flusso è stato troncato dal limite di byte, aggiunge ai coefficienti
// decodificati una stima del contributo dei bit-plane mancanti.
internal sealed partial class BpeDecoder
{
    static void Apply(Blk k, int m, int n, int bAdd, float fAdd)
    {
        if (k.B[m][n] > 0) k.B[m][n] += bAdd;
        else if (k.B[m][n] < 0) k.B[m][n] -= bAdd;
        if (k.F[m][n] > 0) k.F[m][n] += fAdd;
        else if (k.F[m][n] < 0) k.F[m][n] -= fAdd;
    }

    void AdjustOutput(Blk[] blk)
    {
        int totalBlocks = (int)hS;
        int i, m, n;
        if (!hInteger)
        {
            for (i = 0; i < totalBlocks; i++)
                for (m = 0; m < 8; m++)
                    for (n = 0; n < 8; n++)
                        blk[i].F[m][n] = (float)blk[i].B[m][n];
        }
        for (i = 0; i < totalBlocks; i++)
        {
            blk[i].B[0][0] = DeConvTwosComp(unchecked((uint)((int)blk[i].ShiftedDC + (int)blk[i].DcRemainder)), hBitDepthDC);
            blk[i].F[0][0] = (float)blk[i].B[0][0];
        }
        if (rateReached && stopBlock != -1 && stopPlane != -1)
        {
            int bDC = stopPlane <= quantQ ? stopPlane : quantQ;
            if (hInteger)
                AdjustInteger(blk, totalBlocks, bDC);
            else
                AdjustFloat(blk, totalBlocks, bDC);
        }
    }

    void AdjustInteger(Blk[] blk, int totalBlocks, int bDC)
    {
        int i, m, n;
        short beta_1, beta_2;
        float refinement = 0;
        uint bitPlaneCheck;
        if (bDC >= 1)
            for (i = 0; i < totalBlocks; i++) blk[i].B[0][0] += 1 << (bDC - 1);
        if (stopPlane >= 1)
        {
            beta_1 = (short)((1 << (stopPlane - 1)) - 1);
            beta_2 = (short)((1 << stopPlane) - 1);
        }
        else
        {
            beta_1 = 0;
            beta_2 = 0;
        }
        bitPlaneCheck = (uint)(1 << stopPlane);
            if (stoppedStage == 1) {
              for (i = 0; i < totalBlocks; i ++) {
                if (i < stopBlock) {
                  refinement = beta_1;
                } else if (i > stopBlock) {
                  refinement = beta_2;
                }
                for(m = 0; m < 8; m++) for(n = 0; n < 8; n++) {
                  if ((m == 0 && n == 0) || (blk[i].B[m][n] == 0)) continue;
                  if (m > 1 || n > 1) {
                    Apply(blk[i], m, n, (int)(beta_2), beta_2);
                  } else {
                    if (i < stopBlock) {
                      if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                      else refinement = beta_1;
                      Apply(blk[i], m, n, (int)(refinement), refinement);
                    } else if (i > stopBlock) {
                      refinement = beta_2;
                      Apply(blk[i], m, n, (int)(refinement), refinement);
                    } else {
                      if((m <= stopX) && (n <= stopY )) {
                        if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                        else refinement = beta_1;
                        Apply(blk[i], m, n, (int)(refinement), refinement);
                      } else if (( stopX == 1) && ( stopY == 0)) {
                        if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                        else refinement = beta_1;
                        Apply(blk[i], m, n, (int)(refinement), refinement);
                      } else {
                        Apply(blk[i], m, n, (int)(beta_2), beta_2);
                      }
                    }
                  }
                }
              }
            } else if (stoppedStage == 2) {
              for (i = 0; i < totalBlocks; i ++) {
                for(m = 0; m < 8; m++) for(n = 0; n < 8; n++) {
                  if ((m == 0 && n == 0) || (blk[i].B[m][n] == 0)) continue;
                  if ((m > 3 || n >3)) {
                    Apply(blk[i], m, n, (int)(beta_2), beta_2);
                  } else if ((m <= 1) && (n <= 1)) {
                    if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                    else refinement = beta_1;
                    Apply(blk[i], m, n, (int)(refinement), refinement);
                  } else {
                    if (i< stopBlock) {
                      if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                      else refinement = beta_1;
                      Apply(blk[i], m, n, (int)(refinement), refinement);
                    } else if (i > stopBlock) {
                      refinement = beta_2;
                      Apply(blk[i], m, n, (int)(refinement), refinement);
                    } else {
                      if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                      else refinement = beta_1;
                      if ((m < 4) && (n < 4)) {
                        if( stopX < 2) {
                          if (m >= 2) {
                            Apply(blk[i], m, n, (int)(beta_2), beta_2);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if( stopY < 2) {
                          if (m < 2) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else if (n >= 2) {
                            Apply(blk[i], m, n, (int)(beta_2), beta_2);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else {
                          if (m < 2 || n < 2) {
                            if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                            else refinement = beta_1;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if ((m >= stopX) && (n >= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        }
                      } else {
                        Apply(blk[i], m, n, (int)(beta_2), beta_2);
                      }
                    }
                  }
                }
              }
            } else if (stoppedStage == 3) {
              for (i = 0; i < totalBlocks; i ++) {
                for(m = 0; m < 8; m++) for(n = 0; n < 8; n++) {
                  if ((m == 0 && n == 0) || (blk[i].B[m][n] == 0)) continue;
                  if ((m <= 3 && n <= 3)) {
                    if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                    else refinement = beta_1;
                    Apply(blk[i], m, n, (int)(refinement), refinement);
                  } else {
                    if (i < stopBlock) {
                      if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                      else refinement = beta_1;
                      Apply(blk[i], m, n, (int)(refinement), refinement);
                    } else if(i > stopBlock) {
                      refinement = beta_2;
                      Apply(blk[i], m, n, (int)(refinement), refinement);
                    } else {
                      if( stopX < 4) {
                        if (m >= 4) {
                          refinement = beta_2;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if( (stopX < 2) && (stopY < 6)) {
                          if (m >= 2 || n >= 6) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                            continue;
                          } else {
                            if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                            else refinement = beta_1;
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if (stopX < 2) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if ((m < 2) && ( n <= 5)) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                            continue;
                          } else if (m >= 2) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if (stopY < 6) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if( m < 2) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else if (n >= 6) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if((m < 2) || (n < 6)) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        }
                      } else if(stopY < 4) {
                        if ( m < 4) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if (n >= 4) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if( (stopX < 6) && (stopY < 2)) {
                          if (m >= 6 || n >= 2) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                            continue;
                          } else {
                            if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                            else refinement = beta_1;
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if (stopX < 6) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if ((m < 6) && ( n < 2)) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                            continue;
                          } else if (m >= 6) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if (stopY < 2) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if( m < 6) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else if (n >= 2) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if((m < 6) || (n < 2)) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        }
                      } else {
                        if (m < 4 || n < 4) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if( (stopX < 6) && (stopY < 6)) {
                          if (m >= 6 || n >= 6) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                            continue;
                          } else {
                            if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                            else refinement = beta_1;
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if (stopX < 6) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if ((m < 6) && ( n < 6)) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                            continue;
                          } else if (m >= 6) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if (stopY < 6) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if( m < 6) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else if (n >= 6) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if((m < 6) || (n < 6)) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        }
                      }
                    }
                  }
                }
              }
            } else {
              for (i = 0; i < totalBlocks; i ++) {
                if (i < stopBlock) {
                  refinement = beta_1;
                } else if (i > stopBlock) {
                  refinement = beta_2;
                }
                if (i < stopBlock) {
                  for(m = 0; m < 8; m++) for(n = 0; n < 8; n++) {
                    if ((m == 0 && n == 0) || (blk[i].B[m][n] == 0)) continue;
                    Apply(blk[i], m, n, (int)(refinement), refinement);
                  }
                } else if (i > stopBlock) {
                  for(m = 0; m < 8; m++) for(n = 0; n < 8; n++) {
                    if ((m == 0 && n == 0) || (blk[i].B[m][n] == 0)) continue;
                    if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                    else refinement = beta_1;
                    Apply(blk[i], m, n, (int)(refinement), refinement);
                  }
                } else {
                  for(m = 0; m < 8; m++) for(n = 0; n < 8; n++) {
                    if ((m == 0 && n == 0) || (blk[i].B[m][n] == 0)) continue;
                    if ((stopX <= 1) && (stopY <= 1)) {
                      if((m <= stopX) && (n <= stopY )) {
                        refinement = beta_1;
                        Apply(blk[i], m, n, (int)(refinement), refinement);
                      } else if (( stopX == 1) && ( stopY == 0)) {
                        if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                        else refinement = beta_1;
                        Apply(blk[i], m, n, (int)(refinement), refinement);
                      } else {
                        if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                        else refinement = beta_1;
                        Apply(blk[i], m, n, (int)(refinement), refinement);
                      }
                    } else if ((stopX < 4) && (stopY < 4)) {
                      if( m < 2 && n <2) {
                        Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        continue;
                      } else if (m > 3 || n > 3) {
                        if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                        else refinement = beta_1;
                        Apply(blk[i], m, n, (int)(refinement), refinement);
                        continue;
                      }
                      if( stopX < 2) {
                        if (m > 1) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if (m < stopX) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        } else if ((m == stopX) && (n <= stopY)) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        } else {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        }
                      } else if( stopY < 2) {
                        if (m < 2) {
                          refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if (n >= 2) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if (m < stopX) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        } else if ((m == stopX) && (n <= stopY)) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        } else {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        }
                      } else {
                        if (m < 2 || n < 2) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        } else {
                          if (m < stopX) {
                            Apply(blk[i], m, n, (short)(beta_1), beta_1);
                          } else if ((m == stopX) && (n <= stopY)) {
                            Apply(blk[i], m, n, (short)(beta_1), beta_1);
                          } else {
                            if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                            else refinement = beta_1;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          }
                        }
                      }
                    } else {
                      if ((m <= 3 && n <= 3)) {
                        Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        continue;
                      } else if (stopX < 4) {
                        if ( m >= 4) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else {
                          if( (stopX < 2) && (stopY < 6)) {
                            if (m >= 2 || n >= 6) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                              continue;
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else if (stopX < 2) {
                            if ((m < 2) && ( n <= 5)) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              continue;
                            } else if (m >= 2) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else if (stopY < 6) {
                            if( m < 2) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                            } else if (n >= 6) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else {
                            if((m < 2) || (n < 6)) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          }
                        }
                      } else if (stopY < 4) {
                        if ( m < 4) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        } else if (n >= 4) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else {
                          if( (stopX < 6) && (stopY < 2)) {
                            if (m >= 6 || n >= 2) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                              continue;
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else if (stopX < 6) {
                            if ((m < 6) && ( n <= 1)) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              continue;
                            } else if (m >= 6) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else if (stopY < 2) {
                            if( m < 6) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                            } else if (n >= 2) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else {
                            if((m < 6) || (n < 2)) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          }
                        }
                      } else {
                        if ((m < 4) || ( n < 4)) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                          continue;
                        } else {
                          if( (stopX < 6) && (stopY < 6)) {
                            if (m >= 6 || n >= 6) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                              continue;
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else if (stopX < 6) {
                            if ((m < 6) && ( n <= 6)) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              continue;
                            } else if (m >= 6) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else if (stopY < 6) {
                            if( m < 6) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                            } else if (n >= 6) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else {
                            if((m < 6) || (n < 6)) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          }
                        }
                      }
                    }
                  }
                }
              }
            }
    }

    void AdjustFloat(Blk[] blk, int totalBlocks, int bDC)
    {
        int i, m, n;
        float beta_1 = 0, beta_2 = 0;
        float refinement = 0;
        uint bitPlaneCheck = (uint)(1 << stopPlane);
        if (bDC >= 1)
        {
            float temp = (float)((1 << (bDC - 1)) - 0.5);
            for (i = 0; i < totalBlocks; i++) blk[i].F[0][0] += temp;
        }
        if (stopPlane >= 1)
        {
            beta_1 = (float)((1 << (stopPlane - 1)) - 0.5);
            beta_2 = (float)((1 << stopPlane) - 0.5);
        }
        else
        {
            beta_1 = 0;
            if (stopPlane == 0) beta_2 = 0.5f;
        }
            if (stoppedStage == 1) {
              for (i = 0; i < totalBlocks; i ++) {
                if (i < stopBlock) refinement = beta_1;
                else if (i > stopBlock) refinement = beta_2;
                for(m = 0; m < 8; m++) for(n = 0; n < 8; n++) {
                  if ((m == 0 && n == 0) || (blk[i].B[m][n] == 0)) continue;
                  if (m > 1 || n > 1) {
                    Apply(blk[i], m, n, (short)(beta_2), beta_2);
                  } else {
                    if (i < stopBlock) {
                      if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                      else refinement = beta_1;
                      Apply(blk[i], m, n, (int)(refinement), refinement);
                    } else if (i > stopBlock) {
                      refinement = beta_2;
                      Apply(blk[i], m, n, (int)(refinement), refinement);
                    } else {
                      if((m <= stopX) && (n <= stopY )) {
                        if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                        else refinement = beta_1;
                        Apply(blk[i], m, n, (int)(refinement), refinement);
                      } else if (( stopX == 1) && ( stopY == 0)) {
                        if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                        else refinement = beta_1;
                        Apply(blk[i], m, n, (int)(refinement), refinement);
                      } else {
                        Apply(blk[i], m, n, (short)(beta_2), beta_2);
                      }
                    }
                  }
                }
              }
            } else if (stoppedStage == 2) {
              for (i = 0; i < totalBlocks; i ++) {
                for(m = 0; m < 8; m++) for(n = 0; n < 8; n++) {
                  if ((m == 0 && n == 0) || (blk[i].B[m][n] == 0)) continue;
                  if ((m > 3 || n >3)) {
                    Apply(blk[i], m, n, (short)(beta_2), beta_2);
                  } else if ((m <= 1) && (n <= 1)) {
                    if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                    else refinement = beta_1;
                    Apply(blk[i], m, n, (int)(refinement), refinement);
                  } else {
                    if (i< stopBlock) {
                      if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                      else refinement = beta_1;
                      Apply(blk[i], m, n, (int)(refinement), refinement);
                    } else if (i > stopBlock) {
                      refinement = beta_2;
                      Apply(blk[i], m, n, (int)(refinement), refinement);
                    } else {
                      if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                      else refinement = beta_1;
                      if ((m < 4) && (n < 4)) {
                        if( stopX < 2) {
                          if (m >= 2) {
                            Apply(blk[i], m, n, (short)(beta_2), beta_2);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if( stopY < 2) {
                          if (m < 2) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else if (n >= 2) {
                            Apply(blk[i], m, n, (short)(beta_2), beta_2);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else {
                          if (m < 2 || n < 2) {
                            if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                            else refinement = beta_1;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if ((m >= stopX) && (n >= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        }
                      } else {
                        Apply(blk[i], m, n, (short)(beta_2), beta_2);
                      }
                    }
                  }
                }
              }
            } else if (stoppedStage == 3) {
              for (i = 0; i < totalBlocks; i ++) {
                for(m = 0; m < 8; m++) for(n = 0; n < 8; n++) {
                  if ((m == 0 && n == 0) || (blk[i].B[m][n] == 0)) continue;
                  if ((m <= 3 && n <= 3)) {
                    if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                    else refinement = beta_1;
                    Apply(blk[i], m, n, (int)(refinement), refinement);
                  } else {
                    if (i < stopBlock) {
                      if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                      else refinement = beta_1;
                      Apply(blk[i], m, n, (int)(refinement), refinement);
                    } else if(i > stopBlock) {
                      refinement = beta_2;
                      Apply(blk[i], m, n, (int)(refinement), refinement);
                    } else {
                      if( stopX < 4) {
                        if (m >= 4) {
                          refinement = beta_2;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if( (stopX < 2) && (stopY < 6)) {
                          if (m >= 2 || n >= 6) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                            continue;
                          } else {
                            if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                            else refinement = beta_1;
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if (stopX < 2) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if ((m < 2) && ( n <= 5)) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                            continue;
                          } else if (m >= 2) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if (stopY < 6) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if( m < 2) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else if (n >= 6) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if((m < 2) || (n < 6)) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        }
                      } else if(stopY < 4) {
                        if ( m < 4) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if (n >= 4) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if( (stopX < 6) && (stopY < 2)) {
                          if (m >= 6 || n >= 2) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                            continue;
                          } else {
                            if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                            else refinement = beta_1;
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if (stopX < 6) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if ((m < 6) && ( n < 2)) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                            continue;
                          } else if (m >= 6) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if (stopY < 2) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if( m < 6) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else if (n >= 2) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if((m < 6) || (n < 2)) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        }
                      } else {
                        if (m < 4 || n < 4) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if( (stopX < 6) && (stopY < 6)) {
                          if (m >= 6 || n >= 6) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                            continue;
                          } else {
                            if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                            else refinement = beta_1;
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if (stopX < 6) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if ((m < 6) && ( n < 6)) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                            continue;
                          } else if (m >= 6) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else if (stopY < 6) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if( m < 6) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else if (n >= 6) {
                            refinement = beta_2;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        } else {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          if((m < 6) || (n < 6)) {
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          } else {
                            if (m < stopX) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else if ((m == stopX) && (n <= stopY)) {
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              refinement = beta_2;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            }
                          }
                        }
                      }
                    }
                  }
                }
              }
            } else {
              for (i = 0; i < totalBlocks; i ++) {
                if (i < stopBlock) {
                  refinement = beta_1;
                } else if (i > stopBlock) {
                  refinement = beta_2;
                }
                if (i < stopBlock) {
                  for(m = 0; m < 8; m++) for(n = 0; n < 8; n++) {
                    if ((m == 0 && n == 0) || (blk[i].B[m][n] == 0)) continue;
                    Apply(blk[i], m, n, (int)(refinement), refinement);
                  }
                } else if (i > stopBlock) {
                  for(m = 0; m < 8; m++) for(n = 0; n < 8; n++) {
                    if ((m == 0 && n == 0) || (blk[i].B[m][n] == 0)) continue;
                    if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                    else refinement = beta_1;
                    Apply(blk[i], m, n, (int)(refinement), refinement);
                  }
                } else {
                  for(m = 0; m < 8; m++) for(n = 0; n < 8; n++) {
                    if ((m == 0 && n == 0) || (blk[i].B[m][n] == 0)) continue;
                    if ((stopX <= 1) && (stopY <= 1)) {
                      if((m <= stopX) && (n <= stopY )) {
                        refinement = beta_1;
                        Apply(blk[i], m, n, (int)(refinement), refinement);
                      } else if (( stopX == 1) && ( stopY == 0)) {
                        if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                        else refinement = beta_1;
                        Apply(blk[i], m, n, (int)(refinement), refinement);
                      } else {
                        if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                        else refinement = beta_1;
                        Apply(blk[i], m, n, (int)(refinement), refinement);
                      }
                    } else if ((stopX < 4) && (stopY < 4)) {
                      if( m < 2 && n <2) {
                        Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        continue;
                      } else if (m > 3 || n > 3) {
                        if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                        else refinement = beta_1;
                        Apply(blk[i], m, n, (int)(refinement), refinement);
                        continue;
                      }
                      if( stopX < 2) {
                        if (m > 1) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if (m < stopX) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        } else if ((m == stopX) && (n <= stopY)) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        } else {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        }
                      } else if( stopY < 2) {
                        if (m < 2) {
                          refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if (n >= 2) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else if (m < stopX) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        } else if ((m == stopX) && (n <= stopY)) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        } else {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        }
                      } else {
                        if (m < 2 || n < 2) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        } else {
                          if (m < stopX) {
                            Apply(blk[i], m, n, (short)(beta_1), beta_1);
                          } else if ((m == stopX) && (n <= stopY)) {
                            Apply(blk[i], m, n, (short)(beta_1), beta_1);
                          } else {
                            if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                            else refinement = beta_1;
                            Apply(blk[i], m, n, (int)(refinement), refinement);
                          }
                        }
                      }
                    } else {
                      if ((m <= 3 && n <= 3)) {
                        Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        continue;
                      } else if (stopX < 4) {
                        if ( m >= 4) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else {
                          if( (stopX < 2) && (stopY < 6)) {
                            if (m >= 2 || n >= 6) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                              continue;
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else if (stopX < 2) {
                            if ((m < 2) && ( n <= 5)) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              continue;
                            } else if (m >= 2) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else if (stopY < 6) {
                            if( m < 2) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                            } else if (n >= 6) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else {
                            if((m < 2) || (n < 6)) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          }
                        }
                      } else if (stopY < 4) {
                        if ( m < 4) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                        } else if (n >= 4) {
                          if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                          else refinement = beta_1;
                          Apply(blk[i], m, n, (int)(refinement), refinement);
                        } else {
                          if( (stopX < 6) && (stopY < 2)) {
                            if (m >= 6 || n >= 2) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                              continue;
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else if (stopX < 6) {
                            if ((m < 6) && ( n <= 1)) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              continue;
                            } else if (m >= 6) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else if (stopY < 2) {
                            if( m < 6) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                            } else if (n >= 2) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else {
                            if((m < 6) || (n < 2)) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          }
                        }
                      } else {
                        if ((m < 4) || ( n < 4)) {
                          Apply(blk[i], m, n, (short)(beta_1), beta_1);
                          continue;
                        } else {
                          if( (stopX < 6) && (stopY < 6)) {
                            if (m >= 6 || n >= 6) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                              continue;
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else if (stopX < 6) {
                            if ((m < 6) && ( n <= 6)) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              continue;
                            } else if (m >= 6) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else if (stopY < 6) {
                            if( m < 6) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                            } else if (n >= 6) {
                              if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                              else refinement = beta_1;
                              Apply(blk[i], m, n, (int)(refinement), refinement);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          } else {
                            if((m < 6) || (n < 6)) {
                              Apply(blk[i], m, n, (short)(beta_1), beta_1);
                            } else {
                              if (m < stopX) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else if ((m == stopX) && (n <= stopY)) {
                                Apply(blk[i], m, n, (short)(beta_1), beta_1);
                              } else {
                                if ((uint)Math.Abs(blk[i].B[m][n]) > bitPlaneCheck) refinement = beta_2;
                                else refinement = beta_1;
                                Apply(blk[i], m, n, (int)(refinement), refinement);
                              }
                            }
                          }
                        }
                      }
                    }
                  }
                }
              }
            }
    }
}
